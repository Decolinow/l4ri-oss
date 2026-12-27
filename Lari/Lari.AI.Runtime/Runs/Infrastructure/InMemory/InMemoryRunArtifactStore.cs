using System.Collections.Concurrent;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Runtime.Runs.Infrastructure.InMemory;

/// <summary>A run artifact store that keeps artifacts in memory, for a single process.</summary>
public sealed class InMemoryRunArtifactStore : IRunArtifactStore
{
    private readonly ConcurrentDictionary<(string Tenant, Guid Run, string File), RunArtifactRecord> _records = new();

    /// <inheritdoc />
    public ValueTask AddRangeAsync(IReadOnlyList<RunArtifactRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var record in records) _records.TryAdd((record.TenantId, record.RunId.Value, record.FileId), record);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RunArtifactRecord>> ListByRunAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<RunArtifactRecord> list = _records.Values
            .Where(record => record.TenantId == tenantId && record.RunId == runId)
            .OrderBy(record => record.CreatedAt).ThenBy(record => record.WorkspacePath, StringComparer.Ordinal).ToArray();
        return ValueTask.FromResult(list);
    }

    /// <inheritdoc />
    public ValueTask<RunArtifactRecord?> GetAsync(string tenantId, AgentRunId runId, string fileId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_records.GetValueOrDefault((tenantId, runId.Value, fileId)));
    }

    /// <inheritdoc />
    public ValueTask<int> RemoveCreatedBeforeAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var removed = 0;
        foreach (var pair in _records)
            if (pair.Value.CreatedAt < createdBefore && _records.TryRemove(pair.Key, out _)) removed++;
        return ValueTask.FromResult(removed);
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = runIds.Select(runId => runId.Value).ToHashSet();
        var removed = 0;
        foreach (var key in _records.Keys.Where(key => key.Tenant == tenantId && ids.Contains(key.Run)).ToArray())
        {
            if (_records.TryRemove(key, out _)) removed++;
        }

        return ValueTask.FromResult(removed);
    }
}
