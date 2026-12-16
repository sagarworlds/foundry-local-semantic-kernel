# LocalFoundry.Api

[![CI](https://github.com/sagarworlds/foundry-local-semantic-kernel/actions/workflows/ci.yml/badge.svg)](https://github.com/sagarworlds/foundry-local-semantic-kernel/actions/workflows/ci.yml)

A minimal ASP.NET Core Web API that runs a local LLM entirely on-device, combining:

- **[Foundry Local](https://learn.microsoft.com/azure/ai-foundry/foundry-local/)** — the on-device model runtime. It serves an OpenAI-compatible REST endpoint (`http://localhost:5273/v1`) and is also queried directly via its native .NET SDK to list the local model catalog.
- **[Semantic Kernel](https://learn.microsoft.com/semantic-kernel/)** — the orchestration layer. It talks to Foundry Local's OpenAI-compatible endpoint and provides plugins / function-calling (see `Plugins/TimePlugin.cs`).
- **[Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai)** — the framework-neutral `IChatClient` abstraction that the API endpoints code against. It's obtained by adapting Semantic Kernel's `IChatCompletionService` via `.AsChatClient()`, so swapping the underlying provider later doesn't require touching endpoint code.

## How the pieces fit together

```
HTTP request → Minimal API endpoint → IChatClient (Microsoft.Extensions.AI)
                                            │
                              ModelRoutingChatClient (picks the kernel for the
                              requested model, then .AsChatClient() adapter)
                                            │
                              Semantic Kernel IChatCompletionService
                                            │
                         OpenAI-compatible connector (SK) ──► Foundry Local
                                                               (localhost:5273/v1)
```

`/api/agent` goes through `IAgentService` (implemented with Semantic Kernel function-calling), and `/api/foundry/models` goes through `IModelCatalogService`, which talks to Foundry Local's native SDK directly (`Microsoft.AI.Foundry.Local`) to list the on-device model catalog. Endpoints depend only on these abstractions, so each backend can be swapped (or faked in tests) without touching endpoint code.

## Prerequisites

- .NET 10 SDK or later
- [Foundry Local](https://learn.microsoft.com/azure/ai-foundry/foundry-local/get-started) installed:
  ```powershell
  winget install Microsoft.FoundryLocal
  ```
  If winget's install fails with a deployment/timeout error (`0x80072ee2`) — seen on this network because the MSIX download is a bit slow and winget's deployment step times out before it finishes — download the `.msix` directly from the [Foundry Local releases page](https://github.com/microsoft/Foundry-Local/releases) and install it with `Add-AppxPackage -Path <file>.msix` instead.

- Start the daemon **pinned to port 5273** (recent CLI versions default to a random port, which won't match this project's config):
  ```powershell
  foundry server start --port 5273
  ```
- Download and load a model:
  ```powershell
  foundry model download qwen2.5-0.5b
  foundry model load qwen2.5-0.5b
  ```
  Run `foundry model list` to see every alias available for your hardware (the app's `GET /api/foundry/models` endpoint also lists these programmatically once the app is running). `foundry server status` shows the daemon's current port/PID/uptime if you need to double check.

  > Older Foundry Local docs describe a single `foundry model run <alias>` / `foundry service start` command surface. As of CLI v0.10.3 these have been split into the `foundry server` and `foundry model download`/`load` commands shown above — run `foundry --help` if your version differs.

## Configuration

`appsettings.json`:

```json
"FoundryLocal": {
  "Endpoint": "http://localhost:5273/v1",
  "ModelId": "qwen2.5-0.5b",
  "ApiKey": "not-needed",
  "RequestTimeoutSeconds": 120
},
"Agent": {
  "SystemPrompt": "You are a helpful assistant. Use tools when they help answer the question."
},
"Conversations": {
  "MaxConversations": 200,
  "IdleTimeoutMinutes": 120
}
```

- `Endpoint` / `ModelId` must match the port `foundry server start --port <port>` is bound to and the alias `foundry model load <alias>` has loaded.
- `ApiKey` is required by the OpenAI connector's API shape but ignored by Foundry Local.
- `RequestTimeoutSeconds` is how long to wait for Foundry Local before returning `504`. For `/api/chat/stream` it only covers the wait for the first token.

- `Conversations:MaxConversations` / `IdleTimeoutMinutes` bound the in-memory conversation store (see [Server-side conversations](#server-side-conversations)).
- `Agent:SystemPrompt` is the instruction placed ahead of every `/api/agent` conversation.

The settings are validated at startup: the app refuses to start, naming the bad setting, if `Endpoint` isn't an http(s) URL, `ModelId`/`ApiKey`/`SystemPrompt` is empty or the timeout isn't positive.

`AllowedHosts` (also in `appsettings.json`) defaults to `localhost;127.0.0.1;[::1]`, so the API only answers requests addressed to a loopback name and returns `400` for any other `Host` header. The API has no authentication, and binding to `127.0.0.1` alone doesn't stop a web page from reaching it through [DNS rebinding](https://en.wikipedia.org/wiki/DNS_rebinding); checking the `Host` header does. Ports are ignored, so `localhost:5189` and the Docker examples work as is. If you deliberately serve it under another name (behind a reverse proxy, say), add that name, e.g. `AllowedHosts=localhost;api.internal.example` (as an environment variable in Docker: `-e AllowedHosts=...`).

## Running

```powershell
cd LocalFoundry.Api
dotnet run
```

The app starts even if Foundry Local isn't running yet — the chat/agent endpoints will return a `503` with setup instructions until it is.

## Running in Docker

The API can run in a container, but **the model can't**: Foundry Local stays on the host and the container calls it over HTTP.

```bash
foundry server start --port 5273        # on the host, with a model loaded
docker compose up --build               # then open http://localhost:5189/
```

or without Compose:

```bash
docker build -t localfoundry-api .
docker run --rm -p 127.0.0.1:5189:8080 --add-host=host.docker.internal:host-gateway localfoundry-api
```

- The image sets `FoundryLocal__Endpoint=http://host.docker.internal:5273/v1`. Override any setting with an environment variable, using `__` for `:` (for example `-e FoundryLocal__ModelId=phi-4-mini`).
- **Docker Desktop (Windows/macOS):** `host.docker.internal` reaches Foundry Local on the host as is.
- **Linux:** Foundry Local listens only on `127.0.0.1`, which a container on the default bridge network can't reach. Use host networking instead: `docker run --rm --network host -e FoundryLocal__Endpoint=http://localhost:5273/v1 localfoundry-api` (the API is then on port 8080). Host networking has no port mapping to restrict, so also add `-e ASPNETCORE_URLS=http://127.0.0.1:8080`; otherwise the API is reachable from your whole network.
- **Keep the port on 127.0.0.1.** The API has no authentication, and anyone who can reach it can use your model. That is why the examples publish the port as `127.0.0.1:5189:8080` rather than `5189:8080`, which would expose it on every network interface. Only drop the `127.0.0.1:` prefix if you have put something in front of it that restricts access.
- The container listens on port 8080 and runs as a non-root user. `GET /health` tells you whether it can reach Foundry Local.
- The image leaves out the SDK's GPU (CUDA) libraries, since no inference happens in the container.

## Try it in a browser

Open **http://localhost:5189/** — it serves a plain HTML+JS test console (`wwwroot/index.html`) with a panel for each endpoint (chat, streaming chat, agent, model catalog) plus live status badges. It calls the API on the same origin, so no CORS setup is needed. This is the fastest way to check everything is wired correctly without writing any curl commands.

## Endpoints

| Method | Route | Description |
|---|---|---|
| GET | `/` | HTML test console (`wwwroot/index.html`) |
| GET | `/api/info` | Service info (JSON) |
| GET | `/openapi/v1.json` | OpenAPI description of the endpoints below |
| GET | `/health` | `Healthy` (200) if Foundry Local is reachable and the configured model is loaded, `Degraded` (200) if the model isn't loaded, `Unhealthy` (503) if unreachable; JSON body gives the reason |
| POST | `/api/conversations` | Starts a server-side conversation and returns its id |
| GET | `/api/conversations/{id}` | Returns a conversation's transcript |
| DELETE | `/api/conversations/{id}` | Deletes a conversation |
| POST | `/api/chat` | Plain chat via `IChatClient` (Microsoft.Extensions.AI) |
| POST | `/api/chat/stream` | Streaming variant of the above, as Server-Sent Events |
| POST | `/api/agent` | Semantic Kernel chat with function-calling enabled (current time and arithmetic tools) |
| POST | `/api/agent/stream` | Streaming variant of the agent endpoint, as Server-Sent Events |
| GET | `/api/foundry/models` | Lists the local Foundry model catalog via the native SDK |

Example requests:

```bash
curl -X POST http://localhost:5189/api/chat \
  -H "Content-Type: application/json" \
  -d '{"message":"What is the capital of France?"}'

curl -X POST http://localhost:5189/api/agent \
  -H "Content-Type: application/json" \
  -d '{"message":"What time is it right now?"}'

curl http://localhost:5189/api/foundry/models
```

### Agent tools

The agent endpoints let the model call these functions when it decides they help:

| Plugin | Functions |
|---|---|
| `TimePlugin` | `GetCurrentTime` — the server's local date and time |
| `MathPlugin` | `Add`, `Subtract`, `Multiply`, `Divide` — exact arithmetic, which language models are unreliable at |

To add a tool, write a plugin class under `Plugins/` and register it in `AddAgentPlugins()` (`Extensions/ServiceCollectionExtensions.cs`). Very small models (such as `qwen2.5-0.5b`) often ignore or misuse tools; try a larger one if the agent doesn't call them.

### Multi-turn conversations

The API is stateless. To ask a follow-up question, send the earlier turns back in `history` (oldest first); the chat, streaming and agent endpoints all accept it:

```bash
curl -X POST http://localhost:5189/api/chat \
  -H "Content-Type: application/json" \
  -d '{
        "message": "And of Italy?",
        "history": [
          { "role": "user", "content": "What is the capital of France?" },
          { "role": "assistant", "content": "Paris." }
        ]
      }'
```

### Choosing a model per request

Add `"model": "<alias>"` to any chat, streaming or agent request to use a model other than the configured `ModelId` for that request. The alias must be one that `GET /api/foundry/models` lists and that is loaded (`foundry model load <alias>`); if it isn't, Foundry Local's error comes back as a `502`.

```bash
curl -X POST http://localhost:5189/api/chat \
  -H "Content-Type: application/json" \
  -d '{"message":"What is the capital of France?","model":"phi-4-mini"}'
```

The browser test console has a **Model** dropdown filled from the catalog.

### Server-side conversations

Instead of resending `history`, you can let the server keep the transcript:

```bash
# 1. Create a conversation; the response is {"id":"<conversation id>"}
curl -X POST http://localhost:5189/api/conversations

# 2. Send only the new message plus the id, as many times as you like
curl -X POST http://localhost:5189/api/chat \
  -H "Content-Type: application/json" \
  -d '{"message":"What is the capital of France?","conversationId":"<conversation id>"}'

# 3. Read the transcript back, or delete it
curl http://localhost:5189/api/conversations/<conversation id>
curl -X DELETE http://localhost:5189/api/conversations/<conversation id>
```

- One conversation can be used across the chat, streaming and agent endpoints.
- An exchange is recorded only when the model replied in full, so a failed request can simply be retried.
- Conversations are kept **in memory**: they survive a page reload but not an app restart. They are also discarded after `Conversations:IdleTimeoutMinutes` (default 120) without use, or when more than `Conversations:MaxConversations` (default 200) exist (least recently used first). Only the most recent 50 turns are kept.
- An unknown or expired id returns `404`. Sending both `conversationId` and `history` returns `400`.

The browser test console uses this: each panel remembers its conversation id in the browser, so the transcript is still there after a reload, until you click **New conversation**.

## Validation and error responses

Chat and agent requests are validated before reaching the model, otherwise the API returns `400` with a `ValidationProblem` body listing the errors:

- `message` must be present, non-blank and at most 8000 characters.
- `model` is optional; if given it must be 1-100 characters of letters, digits, `.`, `-`, `_` or `:`.
- `conversationId` is optional; it can't be combined with `history`.
- `history` is optional, at most 50 turns. Each turn needs a `role` of `user` or `assistant` (`system` is rejected so callers can't override the agent's instructions) and non-blank `content` of at most 8000 characters.

Failures are handled centrally by `FoundryLocalExceptionHandler`, which logs them and returns [ProblemDetails](https://www.rfc-editor.org/rfc/rfc9457):

| Status | When |
|---|---|
| `400` | Invalid request body (see above) |
| `404` | The `conversationId` doesn't exist or has expired |
| `502` | Foundry Local responded with an error — typically the configured `ModelId` isn't loaded |
| `503` | Foundry Local couldn't be reached — daemon not running, or on a different port than `Endpoint` |
| `504` | Foundry Local didn't answer within `RequestTimeoutSeconds` |
| `500` | Any other, unexpected error (a bug in this app — check the logs) |

`/api/chat/stream` and `/api/agent/stream` respond with `text/event-stream`. Errors that occur before the first token get the status codes above. After that the status is already `200`, so the outcome is reported in the stream itself:

```
event: token
data: {"text":"Hello"}

event: done
data: {}
```

A stream that fails part-way ends with `event: error` and `data: {"status":503,"title":"...","detail":"..."}` instead of `done`, so a client can always tell a finished reply from a broken one.

## Running the tests

```powershell
dotnet test LocalFoundry.Api.Tests
```

The tests don't need Foundry Local: they host the app in-memory with `WebApplicationFactory` and replace `IChatClient`, `IAgentService` and `IModelCatalogService` with fakes.

### Integration tests against a real Foundry Local (optional)

The tests above use fakes, so they can't catch a wrong assumption about how Foundry Local really behaves. A second set runs the app against the real thing. They **skip themselves** unless you opt in, and CI doesn't run them (Foundry Local isn't available there).

```powershell
foundry server start --port 5273
foundry model download qwen2.5-0.5b
foundry model load qwen2.5-0.5b

$env:FOUNDRY_LOCAL_TESTS = "1"          # bash: FOUNDRY_LOCAL_TESTS=1 dotnet test ...
dotnet test LocalFoundry.Api.Tests --filter "FullyQualifiedName~Integration"
```

| Environment variable | Effect |
|---|---|
| `FOUNDRY_LOCAL_TESTS=1` | Runs the integration tests. |
| `FOUNDRY_LOCAL_TESTS_BEHAVIOUR=1` | Also runs the tests whose result depends on how capable the loaded model is. Small models often fail these, so they are a separate switch. |
| `FOUNDRY_LOCAL_TESTS_ENDPOINT` | Foundry Local's URL, if not `http://localhost:5273/v1`. |
| `FOUNDRY_LOCAL_TESTS_MODEL` | Model alias to test with, if not `qwen2.5-0.5b`. |

What they check:

- `/health` reports the model as loaded, and `/api/foundry/models` lists it (this uses Foundry Local's own SDK, so it needs internet access to Microsoft's model catalog).
- Chat and streaming return a reply in the expected format.
- Naming the model explicitly works, and naming an unknown one returns `502` with Foundry Local's message.
- A server-side conversation records each exchange.
- With the behaviour switch: a follow-up question recalls an earlier turn, and the agent uses the calculator tool.

If you opt in but Foundry Local isn't answering, the tests **fail** with the commands to start it, rather than skip. The first run can be slow while the model loads. A `Degraded` health result means no loaded model matched the alias; the failure message lists the model ids Foundry Local reported, which shows whether the model isn't loaded. The health check resolves the configured alias to its exact catalog variant id(s) through `IModelCatalogService` (cached, with the catalog lookup bounded so `/health` stays fast) and only falls back to matching the alias as a prefix of the loaded id when the catalog cannot answer, such as when the native SDK is unavailable.

## Continuous integration

`.github/workflows/ci.yml` runs on every pull request and push to `main`: restore, build with warnings as errors (including missing XML docs), and run the tests. A second job builds the Docker image and checks that the container starts.

Dependabot (`.github/dependabot.yml`) opens weekly pull requests for NuGet and GitHub Actions updates, which CI then checks. The Semantic Kernel, Microsoft.Extensions.AI and Foundry Local packages are updated together as one group.

## Project layout

```
LocalFoundry.Api/
  Program.cs                                 Host setup: DI, exception handling, static files, endpoints
  Extensions/ServiceCollectionExtensions.cs  AddLocalFoundryAi(): Semantic Kernel, IChatClient and service registration
  Endpoints/                                 One class per endpoint group (info, health, chat, agent, models)
  Health/FoundryLocalHealthCheck.cs          Probes Foundry Local's /models endpoint for GET /health
  Health/ConfiguredModelResolver.cs          Cached, latency-bounded alias -> variant id resolution via the catalog (prefix fallback when unavailable)
  Timeouts/ModelRequestTimeout.cs            504 timeout policy for endpoints that call the model
  Conversations/                             Server-side transcripts: IConversationStore (+ in-memory store) and ConversationSession
  ErrorHandling/                             Maps Foundry Local failures to 502/503 ProblemDetails
  Validation/                                ChatRequest validator + endpoint filter
  Options/                                   FoundryLocal, Agent and Conversations settings + validation
  Plugins/                                   Tools the agent can call: TimePlugin (current time), MathPlugin (arithmetic)
  Models/ChatDtos.cs                         Request/response records
  Services/IKernelProvider.cs                Builds the Semantic Kernel for a given model (+ FoundryLocalKernelProvider)
  Services/ModelRoutingChatClient.cs         IChatClient that routes each call to the requested model's kernel
  Services/IAgentService.cs                  Tool-calling agent abstraction (+ SemanticKernelAgentService)
  Services/IModelCatalogService.cs           Model catalog abstraction (+ FoundryLocalCatalogService, lazy SDK wrapper)
  wwwroot/index.html                         Browser test console for all endpoints
LocalFoundry.Api.Tests/                      xUnit unit and in-memory HTTP tests; Integration/ holds the opt-in tests against a real Foundry Local
Dockerfile, docker-compose.yml               Container image for the API (Foundry Local stays on the host)
Directory.Packages.props                     NuGet package versions for both projects (central package management)
LICENSE                                      Apache License 2.0
.github/workflows/ci.yml                     Build and test on pull requests and pushes to main
.github/dependabot.yml                       Weekly NuGet and GitHub Actions update PRs
```

## License

Licensed under the [Apache License, Version 2.0](LICENSE).
