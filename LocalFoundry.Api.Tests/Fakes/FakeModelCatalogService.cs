using LocalFoundry.Api.Models;
using LocalFoundry.Api.Services;

namespace LocalFoundry.Api.Tests.Fakes;

/// <summary>Scriptable <see cref="IModelCatalogService"/> returning a fixed list or throwing.</summary>
public sealed class FakeModelCatalogService : IModelCatalogService
{
    private int _callCount;

    public IReadOnlyList<FoundryModelSummary> Models { get; set; } =
        [new FoundryModelSummary("qwen2.5-0.5b", "qwen2.5-0.5b-instruct-generic-cpu:4")];

    public Exception? ExceptionToThrow { get; set; }

    /// <summary>How long a call takes (honouring cancellation), to exercise slow-catalog paths.</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;

    /// <summary>How many times the catalog was asked for its list.</summary>
    public int CallCount => Volatile.Read(ref _callCount);

    public async Task<IReadOnlyList<FoundryModelSummary>> ListModelsAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _callCount);

        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        return Models;
    }
}
