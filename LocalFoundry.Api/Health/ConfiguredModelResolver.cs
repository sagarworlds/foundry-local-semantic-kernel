using LocalFoundry.Api.Models;
using LocalFoundry.Api.Services;

namespace LocalFoundry.Api.Health;

/// <summary>
/// Resolves the configured model alias to the full variant id(s) it maps to in the Foundry Local
/// catalog, so the health check can compare loaded models by exact id instead of by alias prefix.
/// </summary>
/// <remarks>
/// <para>
/// Aliases and variant ids do not relate by prefix in both directions: <c>phi-4</c> is a prefix of
/// <c>phi-4-mini</c>'s variant id, while <c>deepseek-r1-7b</c> is not a prefix of its own. Only the
/// catalog knows the alias to id mapping, so this resolver asks <see cref="IModelCatalogService"/>
/// for it.
/// </para>
/// <para>
/// The catalog SDK can be slow to initialize (or unavailable entirely), so resolution never blocks
/// a health probe for long: a single background fetch is started on a cache miss, the caller waits
/// at most the probe wait timeout (<see cref="DefaultProbeWaitTimeout"/>) for it, and the result is then cached.
/// While no catalog answer is available (fetch still running, failed, or the alias is not in the
/// catalog) <see cref="GetExpectedModelIdsAsync"/> returns <see langword="null"/> and the caller
/// falls back to its previous heuristic. Failures are retried only after a short cooldown, so a
/// broken SDK does not turn every health probe into a catalog call.
/// </para>
/// </remarks>
public sealed class ConfiguredModelResolver
{
    /// <summary>How long a caller waits for a cache-miss fetch before falling back. Bounds the extra latency a probe can incur.</summary>
    public static readonly TimeSpan DefaultProbeWaitTimeout = TimeSpan.FromSeconds(1);

    /// <summary>How long the background catalog fetch may run before it is cancelled and treated as unavailable.</summary>
    public static readonly TimeSpan DefaultFetchTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a successful alias resolution is reused before it is refreshed in the background.</summary>
    public static readonly TimeSpan DefaultPositiveTtl = TimeSpan.FromMinutes(10);

    /// <summary>How long to wait before retrying the catalog after a failure, a timeout, or an alias the catalog does not list.</summary>
    public static readonly TimeSpan DefaultFailureTtl = TimeSpan.FromSeconds(30);

    private readonly IModelCatalogService _catalog;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ConfiguredModelResolver> _logger;
    private readonly TimeSpan _probeWaitTimeout;
    private readonly TimeSpan _fetchTimeout;
    private readonly TimeSpan _positiveTtl;
    private readonly TimeSpan _failureTtl;

    // Guarded by _gate. Catalog fetches run on a background task so a probe never waits on the
    // SDK's own initialization; at most one fetch is in flight at a time. The full catalog
    // snapshot is cached so different aliases reuse it without evicting one another.
    private readonly object _gate = new();
    private IReadOnlyList<FoundryModelSummary>? _cachedCatalog;
    private DateTimeOffset _freshUntil;
    private DateTimeOffset _missingRetryAfter;
    private DateTimeOffset _nextAttemptAfter;
    private Task? _fetchTask;
    private bool _fetchInFlight;

    /// <summary>Creates the resolver.</summary>
    /// <param name="catalog">Supplies the alias to variant id mapping.</param>
    /// <param name="timeProvider">Clock used for cache expiry.</param>
    /// <param name="logger">Logs catalog failures (the caller falls back when resolution is unavailable).</param>
    /// <param name="probeWaitTimeout">How long <see cref="GetExpectedModelIdsAsync"/> waits for a background fetch before returning the fallback signal. Defaults to <see cref="DefaultProbeWaitTimeout"/>.</param>
    /// <param name="fetchTimeout">How long a background catalog fetch may run. Defaults to <see cref="DefaultFetchTimeout"/>.</param>
    /// <param name="positiveTtl">How long a successful resolution stays fresh. Defaults to <see cref="DefaultPositiveTtl"/>.</param>
    /// <param name="failureTtl">How long to wait before retrying after a failed fetch. Defaults to <see cref="DefaultFailureTtl"/>.</param>
    public ConfiguredModelResolver(
        IModelCatalogService catalog,
        TimeProvider timeProvider,
        ILogger<ConfiguredModelResolver> logger,
        TimeSpan? probeWaitTimeout = null,
        TimeSpan? fetchTimeout = null,
        TimeSpan? positiveTtl = null,
        TimeSpan? failureTtl = null)
    {
        _catalog = catalog;
        _timeProvider = timeProvider;
        _logger = logger;
        _probeWaitTimeout = RequirePositive(probeWaitTimeout ?? DefaultProbeWaitTimeout, nameof(probeWaitTimeout));
        _fetchTimeout = RequirePositive(fetchTimeout ?? DefaultFetchTimeout, nameof(fetchTimeout));
        _positiveTtl = RequirePositive(positiveTtl ?? DefaultPositiveTtl, nameof(positiveTtl));
        _failureTtl = RequirePositive(failureTtl ?? DefaultFailureTtl, nameof(failureTtl));
    }

    /// <summary>
    /// Returns the variant id(s) the configured alias maps to, or <see langword="null"/> when the
    /// catalog cannot answer (unavailable, still fetching, or the alias is not listed), in which
    /// case the caller should fall back to its heuristic match.
    /// </summary>
    /// <param name="modelId">The configured model alias (or full variant id).</param>
    /// <param name="cancellationToken">Cancels the wait for an in-flight fetch; a background fetch already running is not cancelled.</param>
    /// <returns>The expected variant ids, or <see langword="null"/> if unavailable.</returns>
    public async Task<IReadOnlyList<string>?> GetExpectedModelIdsAsync(string modelId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        Task? fetchToWait;
        bool waitedForFetch = false;

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            if (_cachedCatalog is not null)
            {
                var cached = ResolveExpectedIds(_cachedCatalog, modelId);
                if (cached.Count > 0 && now < _freshUntil)
                {
                    return cached;
                }

                // Wait out the cooldown before re-querying for an alias the catalog did not list.
                if (cached.Count == 0 && now < _missingRetryAfter)
                {
                    return null;
                }
            }

            if (!_fetchInFlight && now >= _nextAttemptAfter)
            {
                _fetchInFlight = true;
                fetchToWait = _fetchTask = Task.Run(FetchAsync);
            }
            else
            {
                fetchToWait = _fetchTask;
            }
        }

        if (fetchToWait is not null)
        {
            // Bound the latency this probe absorbs: if the fetch has not landed within the wait
            // budget, answer with whatever is cached (possibly nothing) and let a later probe
            // benefit from the background fetch once it completes.
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(fetchToWait, Task.Delay(_probeWaitTimeout, _timeProvider, waitCts.Token)).ConfigureAwait(false);
            waitCts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            waitedForFetch = fetchToWait.IsCompleted;
        }

        IReadOnlyList<string>? resolved;
        bool catalogAnsweredMissing;

        lock (_gate)
        {
            // A fresh answer if the fetch landed, the previous (stale) answer while a refresh is
            // running, or null when the catalog has not answered yet (or does not list this alias).
            resolved = _cachedCatalog is not null ? ResolveExpectedIds(_cachedCatalog, modelId) : null;
            catalogAnsweredMissing = waitedForFetch && _cachedCatalog is not null && _nextAttemptAfter == default && resolved is { Count: 0 };
        }

        if (catalogAnsweredMissing)
        {
            _logger.LogDebug(
                "The Foundry Local catalog has no entry for model '{ModelId}'; the health check will fall back to its prefix heuristic.",
                modelId);
        }

        return resolved is { Count: > 0 } ? resolved : null;
    }

    private async Task FetchAsync()
    {
        using var timeout = new CancellationTokenSource(_fetchTimeout, _timeProvider);
        try
        {
            var models = await _catalog.ListModelsAsync(timeout.Token).ConfigureAwait(false);
            var snapshot = models?
                .Where(model => !string.IsNullOrWhiteSpace(model.Id))
                .ToList() ?? [];

            lock (_gate)
            {
                var now = _timeProvider.GetUtcNow();
                _cachedCatalog = snapshot;
                _freshUntil = now + _positiveTtl;
                _missingRetryAfter = now + _failureTtl;
                _nextAttemptAfter = default;
            }
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Resolving models through the Foundry Local catalog timed out after {FetchTimeout}; the health check will fall back to its prefix heuristic.",
                _fetchTimeout);
            MarkFailure();
        }
        catch (Exception ex)
        {
            // Any catalog failure (SDK not installed, native library missing, catalog unreachable)
            // only loses the exact match for now; the runtime probe itself already succeeded.
            _logger.LogWarning(
                ex,
                "Could not resolve models through the Foundry Local catalog; the health check will fall back to its prefix heuristic.");
            MarkFailure();
        }
        finally
        {
            lock (_gate)
            {
                _fetchInFlight = false;
                _fetchTask = null;
            }
        }
    }

    private void MarkFailure()
    {
        // Keep any stale positive answer: it is better than the heuristic while the catalog is
        // briefly unavailable, and the cooldown prevents hammering a failing SDK on every probe.
        lock (_gate)
        {
            _nextAttemptAfter = _timeProvider.GetUtcNow() + _failureTtl;
        }
    }

    // An entry matches when its alias is the configured model, or when the configured model is
    // already a full variant id listed in the catalog.
    private static IReadOnlyList<string> ResolveExpectedIds(IReadOnlyList<FoundryModelSummary> models, string modelId)
    {
        var target = modelId.Trim();

        return models
            .Where(model => string.Equals(model.Alias?.Trim(), target, StringComparison.OrdinalIgnoreCase)
                || string.Equals(model.Id.Trim(), target, StringComparison.OrdinalIgnoreCase))
            .Select(model => model.Id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static TimeSpan RequirePositive(TimeSpan value, string paramName) =>
        value > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(paramName, value, "Timeouts and cache lifetimes must be positive.");
}
