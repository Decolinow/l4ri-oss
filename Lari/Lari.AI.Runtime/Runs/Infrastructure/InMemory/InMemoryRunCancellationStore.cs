using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Runs.Infrastructure.InMemory;

/// <summary>A run cancellation store that keeps requests in memory, for a single process.</summary>
public sealed class InMemoryRunCancellationStore : IRunCancellationStore
{
    private readonly ConcurrentDictionary<Guid, byte> _requested = new();

    /// <inheritdoc />
    public ValueTask RequestCancellationAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        _requested[runId.Value] = 0;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> IsCancellationRequestedAsync(AgentRunId runId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_requested.ContainsKey(runId.Value));

    /// <inheritdoc />
    public ValueTask ClearAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        _requested.TryRemove(runId.Value, out _);
        return ValueTask.CompletedTask;
    }
}
