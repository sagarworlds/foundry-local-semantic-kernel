using System.Diagnostics;
using LocalFoundry.Api.Health;
using LocalFoundry.Api.Models;
using LocalFoundry.Api.Options;
using LocalFoundry.Api.Tests.Fakes;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalFoundry.Api.Tests;

/// <summary>
/// Health-check matching tests, driven directly (not over HTTP) so each test picks its own
/// configured alias, catalog contents and loaded-model list. The catalog entries and loaded ids
/// below are the real ones from Foundry Local's catalog that the alias-prefix heuristic got wrong
/// in both directions (see issue #16).
/// </summary>
public sealed class FoundryLocalHealthCheckTests
{
    // Aliases that are not a prefix of their own variant id: the old heuristic reported these
    // Degraded even when loaded.
    [Theory]
    [InlineData("deepseek-r1-7b", "deepseek-r1-distill-qwen-7b-generic-cpu:4")]
    [InlineData("deepseek-r1-14b", "deepseek-r1-distill-qwen-14b-generic-cpu:4")]
    [InlineData("mistral-7b-v0.2", "mistralai-Mistral-7B-Instruct-v0-2-generic-cpu:3")]
    [InlineData("whisper-base", "openai-whisper-base-generic-cpu:1")]
    [InlineData("whisper-large-v3-turbo", "openai-whisper-large-v3-turbo-generic-cpu:2")]
    public async Task CatalogResolvesAliasThatIsNotAPrefixOfItsId_LoadedVariantIsHealthy(string alias, string variantId)
    {
        var catalog = CatalogWith((alias, variantId));
        var check = CreateCheck(alias, Loaded(variantId), catalog);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    // Aliases that are a prefix of a *different* model's variant id: the old heuristic reported
    // these Healthy when only the other model was loaded.
    [Theory]
    [InlineData("phi-4", "Phi-4-instruct-generic-cpu:1", "Phi-4-mini-instruct-generic-cpu:5")]
    [InlineData("phi-4", "Phi-4-instruct-generic-cpu:1", "Phi-4-reasoning-generic-cpu:1")]
    [InlineData("phi-4-mini", "Phi-4-mini-instruct-generic-cpu:5", "Phi-4-mini-reasoning-generic-cpu:3")]
    [InlineData("qwen3.5-2b", "qwen3.5-2b-instruct-generic-cpu:1", "qwen3.5-2b-text-generic-cpu:1")]
    public async Task CatalogResolvesAliasThatPrefixesAnotherModel_OnlyPrefixMatchIsDegraded(
        string alias, string variantId, string loadedId)
    {
        // The loaded model is a different catalog alias, so resolving the configured alias must
        // not match it even though the alias is a prefix of its variant id.
        var catalog = CatalogWith((alias, variantId), ("other-model", loadedId));
        var check = CreateCheck(alias, Loaded(loadedId), catalog);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains($"loaded: {loadedId}", result.Description);
    }

    [Fact]
    public async Task CatalogResolvedVariantLoaded_ExactMatchIsHealthy()
    {
        var check = CreateCheck("phi-4", Loaded("Phi-4-instruct-generic-cpu:1"), CatalogWith(("phi-4", "Phi-4-instruct-generic-cpu:1")));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task CatalogResolvedVariantLoadedWithNewerVersionSuffix_IsHealthy()
    {
        // The :<version> tail is a revision of the same catalog entry, not a different model.
        var check = CreateCheck("phi-4-mini", Loaded("Phi-4-mini-instruct-generic-cpu:9"), CatalogWith(("phi-4-mini", "Phi-4-mini-instruct-generic-cpu:5")));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task CatalogResolvedAlias_BareAliasLoadedInRuntime_IsHealthy()
    {
        // If the runtime lists the configured alias itself rather than the variant id, an exact
        // match still counts without re-enabling prefix matching.
        var check = CreateCheck("qwen2.5-0.5b", Loaded("qwen2.5-0.5b"), CatalogWith(("qwen2.5-0.5b", "qwen2.5-0.5b-instruct-generic-cpu:4")));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task CatalogUnavailable_FallsBackToPrefixHeuristic()
    {
        var catalog = new FakeModelCatalogService { ExceptionToThrow = new FoundryLocalException("SDK unavailable") };
        var check = CreateCheck("qwen2.5-0.5b", Loaded("qwen2.5-0.5b-instruct-generic-cpu:4"), catalog);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task CatalogUnavailable_FallbackHasTheOldPrefixLimitations()
    {
        // Documented trade-off of the fallback: without the catalog there is no way to know that
        // this variant belongs to deepseek-r1-7b, so the prefix heuristic still misses it. The
        // runtime probe itself succeeded, so this is Degraded, not Unhealthy.
        var catalog = new FakeModelCatalogService { ExceptionToThrow = new FoundryLocalException("SDK unavailable") };
        var check = CreateCheck("deepseek-r1-7b", Loaded("deepseek-r1-distill-qwen-7b-generic-cpu:4"), catalog);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task AliasNotInCatalog_FallsBackToPrefixHeuristic()
    {
        var catalog = CatalogWith(("qwen2.5-0.5b", "qwen2.5-0.5b-instruct-generic-cpu:4"));
        var check = CreateCheck("custom-model", Loaded("custom-model-variant:1"), catalog);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task CatalogUnavailable_ExactConfiguredIdLoaded_IsHealthy()
    {
        var catalog = new FakeModelCatalogService { ExceptionToThrow = new FoundryLocalException("SDK unavailable") };
        var check = CreateCheck("some-full-variant-id:3", Loaded("some-full-variant-id:3"), catalog);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task SlowCatalog_ProbeFallsBackWithinItsWaitBudgetInsteadOfBlocking()
    {
        // The catalog takes 5s; the probe must answer (via the fallback) in roughly the resolver's
        // 200ms wait budget, not after the catalog. The loaded id matches the configured alias by
        // exact id, which the fallback also accepts, so the result is Healthy either way -- what
        // this pins down is the elapsed time.
        var catalog = new FakeModelCatalogService
        {
            ExceptionToThrow = new FoundryLocalException("SDK unavailable"),
            Delay = TimeSpan.FromSeconds(5),
        };
        var check = CreateCheck("qwen2.5-0.5b", Loaded("qwen2.5-0.5b"), catalog, probeWaitTimeout: TimeSpan.FromMilliseconds(200));

        var stopwatch = Stopwatch.StartNew();
        var result = await check.CheckHealthAsync(new HealthCheckContext());
        stopwatch.Stop();

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Probe took {stopwatch.Elapsed}, expected it to fall back without waiting for the slow catalog.");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"status":"ok"}""")]
    [InlineData("null")]
    public async Task NonOpenAiJsonResponse_IsUnhealthy(string responseBody)
    {
        var check = CreateCheck("qwen2.5-0.5b", responseBody, CatalogWith(("qwen2.5-0.5b", "qwen2.5-0.5b-instruct-generic-cpu:4")));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("did not return a valid OpenAI model list", result.Description);
    }

    private static FakeModelCatalogService CatalogWith(params (string Alias, string Id)[] entries) => new()
    {
        Models = entries.Select(entry => new FoundryModelSummary(entry.Alias, entry.Id)).ToList(),
    };

    private static string Loaded(params string[] ids) =>
        "{\"data\":[" + string.Join(",", ids.Select(id => $"{{\"id\":\"{id}\"}}")) + "]}";

    private static FoundryLocalHealthCheck CreateCheck(
        string modelId,
        string loadedModelsBody,
        FakeModelCatalogService catalog,
        TimeSpan? probeWaitTimeout = null)
    {
        var handler = new StubHttpMessageHandler { Body = loadedModelsBody };
        var httpClientFactory = new StubHttpClientFactory(handler);
        var options = Microsoft.Extensions.Options.Options.Create(new FoundryLocalOptions
        {
            Endpoint = "http://localhost:5273/v1",
            ModelId = modelId,
        });
        var resolver = new ConfiguredModelResolver(
            catalog,
            TimeProvider.System,
            NullLogger<ConfiguredModelResolver>.Instance,
            probeWaitTimeout: probeWaitTimeout);
        return new FoundryLocalHealthCheck(httpClientFactory, options, resolver);
    }

    private sealed class StubHttpClientFactory(StubHttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
