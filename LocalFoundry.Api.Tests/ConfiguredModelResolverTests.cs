using System.Diagnostics;
using LocalFoundry.Api.Health;
using LocalFoundry.Api.Models;
using LocalFoundry.Api.Tests.Fakes;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalFoundry.Api.Tests;

/// <summary>
/// Cache, cooldown and latency behaviour of <see cref="ConfiguredModelResolver"/>: the health
/// probe must reuse a catalog answer, stay fast while one is being fetched, and fall back
/// (null) instead of failing when the catalog cannot answer.
/// </summary>
public sealed class ConfiguredModelResolverTests
{
    [Fact]
    public async Task ResolvesAliasToItsCatalogVariantId()
    {
        var catalog = new FakeModelCatalogService
        {
            Models =
            [
                new FoundryModelSummary("phi-4", "Phi-4-instruct-generic-cpu:1"),
                new FoundryModelSummary("deepseek-r1-7b", "deepseek-r1-distill-qwen-7b-generic-cpu:4"),
            ],
        };
        var resolver = CreateResolver(catalog, TimeProvider.System);

        var expected = await resolver.GetExpectedModelIdsAsync("deepseek-r1-7b", CancellationToken.None);

        Assert.Equal(["deepseek-r1-distill-qwen-7b-generic-cpu:4"], expected);
    }

    [Fact]
    public async Task ResolvesConfiguredFullVariantId()
    {
        var catalog = new FakeModelCatalogService
        {
            Models = [new FoundryModelSummary("phi-4-mini", "Phi-4-mini-instruct-generic-cpu:5")],
        };
        var resolver = CreateResolver(catalog, TimeProvider.System);

        var expected = await resolver.GetExpectedModelIdsAsync("Phi-4-mini-instruct-generic-cpu:5", CancellationToken.None);

        Assert.Equal(["Phi-4-mini-instruct-generic-cpu:5"], expected);
    }

    [Fact]
    public async Task ReturnsEveryVariantListedForTheAlias()
    {
        var catalog = new FakeModelCatalogService
        {
            Models =
            [
                new FoundryModelSummary("some-model", "some-model-generic-cpu:1"),
                new FoundryModelSummary("some-model", "some-model-cuda:1"),
                new FoundryModelSummary("other-model", "other-model-generic-cpu:1"),
            ],
        };
        var resolver = CreateResolver(catalog, TimeProvider.System);

        var expected = await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None);

        Assert.Equal(["some-model-generic-cpu:1", "some-model-cuda:1"], expected);
    }

    [Fact]
    public async Task SuccessfulResolutionIsCachedUntilItsTtlExpires()
    {
        var catalog = new FakeModelCatalogService
        {
            Models = [new FoundryModelSummary("some-model", "some-model:1")],
        };
        var time = new ManualTimeProvider();
        var resolver = CreateResolver(catalog, time);

        Assert.Equal(["some-model:1"], await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        catalog.Models = [new FoundryModelSummary("some-model", "some-model:2")];

        // Still fresh: the cached answer is reused without asking the catalog again.
        Assert.Equal(["some-model:1"], await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(1, catalog.CallCount);

        time.Advance(ConfiguredModelResolver.DefaultPositiveTtl + TimeSpan.FromSeconds(1));

        Assert.Equal(["some-model:2"], await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(2, catalog.CallCount);
    }

    [Fact]
    public async Task CatalogFailureReturnsNullAndIsNotRetriedUntilTheCooldownExpires()
    {
        var catalog = new FakeModelCatalogService { ExceptionToThrow = new FoundryLocalException("SDK unavailable") };
        var time = new ManualTimeProvider();
        var resolver = CreateResolver(catalog, time);

        Assert.Null(await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Null(await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(1, catalog.CallCount);

        time.Advance(ConfiguredModelResolver.DefaultFailureTtl + TimeSpan.FromSeconds(1));

        Assert.Null(await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(2, catalog.CallCount);
    }

    [Fact]
    public async Task AliasMissingFromCatalogReturnsNull()
    {
        var catalog = new FakeModelCatalogService
        {
            Models = [new FoundryModelSummary("some-model", "some-model:1")],
        };
        var resolver = CreateResolver(catalog, TimeProvider.System);

        Assert.Null(await resolver.GetExpectedModelIdsAsync("not-in-catalog", CancellationToken.None));
    }

    [Fact]
    public async Task SlowCatalogFirstCallFallsBackQuicklyThenTheBackgroundFetchPopulatesTheCache()
    {
        var catalog = new FakeModelCatalogService
        {
            Models = [new FoundryModelSummary("some-model", "some-model:1")],
            Delay = TimeSpan.FromSeconds(2),
        };
        // The probe waits only 100ms for the background fetch; the fetch itself may take 10s.
        var resolver = CreateResolver(catalog, TimeProvider.System, probeWaitTimeout: TimeSpan.FromMilliseconds(100));

        var stopwatch = Stopwatch.StartNew();
        var first = await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None);
        stopwatch.Stop();

        Assert.Null(first);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"First call took {stopwatch.Elapsed}; expected it to fall back within the probe wait budget.");
        Assert.Equal(1, catalog.CallCount);

        // Later calls keep waiting only the short budget each time, until the fetch lands and the
        // answer is served from cache -- all from the single background fetch.
        IReadOnlyList<string>? resolved = null;
        var deadline = Stopwatch.StartNew();
        while (resolved is null && deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            resolved = await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None);
        }

        Assert.Equal(["some-model:1"], resolved);
        Assert.Equal(1, catalog.CallCount);
    }

    [Fact]
    public async Task BackgroundFetchTimeoutReturnsNullAndNegativeCaches()
    {
        var catalog = new FakeModelCatalogService
        {
            Models = [new FoundryModelSummary("some-model", "some-model:1")],
            // The fake honours the fetch token, so the background fetch is cancelled at 200ms.
            Delay = TimeSpan.FromSeconds(30),
        };
        var resolver = CreateResolver(
            catalog,
            TimeProvider.System,
            probeWaitTimeout: TimeSpan.FromSeconds(5),
            fetchTimeout: TimeSpan.FromMilliseconds(200));

        var stopwatch = Stopwatch.StartNew();
        Assert.Null(await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Call took {stopwatch.Elapsed}; expected the fetch timeout to bound it.");
        Assert.Equal(1, catalog.CallCount);

        // Inside the failure cooldown the catalog is not asked again.
        Assert.Null(await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(1, catalog.CallCount);
    }

    [Fact]
    public async Task DifferentAliasesReuseTheSameCachedCatalogWithoutEvictingEachOther()
    {
        var catalog = new FakeModelCatalogService
        {
            Models =
            [
                new FoundryModelSummary("phi-4", "Phi-4-instruct-generic-cpu:1"),
                new FoundryModelSummary("deepseek-r1-7b", "deepseek-r1-distill-qwen-7b-generic-cpu:4"),
            ],
        };
        var time = new ManualTimeProvider();
        var resolver = CreateResolver(catalog, time);

        Assert.Equal(["Phi-4-instruct-generic-cpu:1"], await resolver.GetExpectedModelIdsAsync("phi-4", CancellationToken.None));
        Assert.Null(await resolver.GetExpectedModelIdsAsync("not-in-catalog", CancellationToken.None));
        Assert.Equal(["deepseek-r1-distill-qwen-7b-generic-cpu:4"], await resolver.GetExpectedModelIdsAsync("deepseek-r1-7b", CancellationToken.None));
        Assert.Equal(1, catalog.CallCount);
    }

    [Fact]
    public async Task AliasMissingFromCatalogIsNotRetriedUntilCooldownExpires()
    {
        var catalog = new FakeModelCatalogService
        {
            Models = [new FoundryModelSummary("some-model", "some-model:1")],
        };
        var time = new ManualTimeProvider();
        var resolver = CreateResolver(catalog, time);

        Assert.Null(await resolver.GetExpectedModelIdsAsync("later-model", CancellationToken.None));
        Assert.Equal(1, catalog.CallCount);

        catalog.Models =
        [
            new FoundryModelSummary("some-model", "some-model:1"),
            new FoundryModelSummary("later-model", "later-model:1"),
        ];

        // Inside the cooldown, a missing alias does not re-query the catalog (while known entries stay fresh).
        Assert.Null(await resolver.GetExpectedModelIdsAsync("later-model", CancellationToken.None));
        Assert.Equal(["some-model:1"], await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(1, catalog.CallCount);

        time.Advance(ConfiguredModelResolver.DefaultFailureTtl + TimeSpan.FromSeconds(1));

        Assert.Equal(["later-model:1"], await resolver.GetExpectedModelIdsAsync("later-model", CancellationToken.None));
        Assert.Equal(2, catalog.CallCount);
    }

    [Fact]
    public async Task RefreshFailurePreservesStaleCatalogAnswerUntilCooldownExpires()
    {
        var catalog = new FakeModelCatalogService
        {
            Models = [new FoundryModelSummary("some-model", "some-model:1")],
        };
        var time = new ManualTimeProvider();
        var resolver = CreateResolver(catalog, time);

        Assert.Equal(["some-model:1"], await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(1, catalog.CallCount);

        time.Advance(ConfiguredModelResolver.DefaultPositiveTtl + TimeSpan.FromSeconds(1));
        catalog.ExceptionToThrow = new FoundryLocalException("SDK unavailable");

        // Refresh fails, so the stale cached resolution is retained and failures respect the cooldown.
        Assert.Equal(["some-model:1"], await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(["some-model:1"], await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(2, catalog.CallCount);

        catalog.ExceptionToThrow = null;
        catalog.Models = [new FoundryModelSummary("some-model", "some-model:2")];
        time.Advance(ConfiguredModelResolver.DefaultFailureTtl + TimeSpan.FromSeconds(1));

        Assert.Equal(["some-model:2"], await resolver.GetExpectedModelIdsAsync("some-model", CancellationToken.None));
        Assert.Equal(3, catalog.CallCount);
    }

    [Fact]
    public async Task CancelledTokenThrowsWithoutCallingCatalog()
    {
        var catalog = new FakeModelCatalogService();
        var resolver = CreateResolver(catalog, TimeProvider.System);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => resolver.GetExpectedModelIdsAsync("qwen2.5-0.5b", cts.Token));
        Assert.Equal(0, catalog.CallCount);
    }

    [Fact]
    public async Task BlankModelIdReturnsNullWithoutCallingCatalog()
    {
        var catalog = new FakeModelCatalogService();
        var resolver = CreateResolver(catalog, TimeProvider.System);

        Assert.Null(await resolver.GetExpectedModelIdsAsync("  ", CancellationToken.None));
        Assert.Equal(0, catalog.CallCount);
    }

    private static ConfiguredModelResolver CreateResolver(
        FakeModelCatalogService catalog,
        TimeProvider timeProvider,
        TimeSpan? probeWaitTimeout = null,
        TimeSpan? fetchTimeout = null) =>
        new(catalog, timeProvider, NullLogger<ConfiguredModelResolver>.Instance, probeWaitTimeout, fetchTimeout);
}
