using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>
/// In-process memory graph: the reference implementation of <see cref="IMemoryGraphStore"/> and <see cref="IMemoryGraphExplorer"/> that
/// the Neo4j store is tested against, and the store used by tests. Nothing survives a restart, so it is never registered by default.
/// Every call is scoped by tenant and user; an entity id of another user is "not found".
/// </summary>
public sealed class InMemoryMemoryGraphStore : IMemoryGraphStore, IMemoryGraphRecordSource, IMemoryGraphExplorer, IMemoryGraphStoreResolver
{
    private readonly object _gate = new();
    private readonly RecordBackedMemoryGraphExplorer _explorer;
    private readonly Dictionary<(string Tenant, string User), Dictionary<string, MemoryGraphRecord>> _graphs = [];

    /// <summary>Creates an empty store.</summary>
    public InMemoryMemoryGraphStore()
    {
        _explorer = new RecordBackedMemoryGraphExplorer(this);
    }

    /// <inheritdoc />
    public ValueTask<MemoryGraphStoreHandle?> ResolveAsync(string tenantId, CancellationToken cancellationToken)
        => ValueTask.FromResult<MemoryGraphStoreHandle?>(new MemoryGraphStoreHandle(this, this, "memory"));

    // ---------------------------------------------------------------- writes

    /// <inheritdoc />
    public Task ReplaceMemoryGraphAsync(MemoryGraphWrite write, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_graphs.TryGetValue((write.TenantId, write.UserId), out var memories))
            {
                memories = new Dictionary<string, MemoryGraphRecord>(StringComparer.Ordinal);
                _graphs[(write.TenantId, write.UserId)] = memories;
            }

            memories[write.Memory.Id] = new MemoryGraphRecord(write.Memory, write.ExtractorVersion, write.ExtractedAt, write.Entities, write.Relations);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<int> DeleteMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_graphs.TryGetValue((tenantId, userId), out var memories) && memories.Remove(memoryId))
            {
                if (memories.Count == 0)
                {
                    _graphs.Remove((tenantId, userId));
                }

                return Task.FromResult(1);
            }
        }

        return Task.FromResult(0);
    }

    /// <inheritdoc />
    public Task<int> DeleteUserAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_graphs.Remove((tenantId, userId), out var memories) ? memories.Count : 0);
        }
    }

    /// <inheritdoc />
    public Task<int> DeleteTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var keys = _graphs.Keys.Where(key => key.Tenant == tenantId).ToList();
            var count = keys.Sum(key => _graphs[key].Count);
            foreach (var key in keys)
            {
                _graphs.Remove(key);
            }

            return Task.FromResult(count);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListMemoryIdsAsync(
        string tenantId, string userId, int limit, string? after, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<string> ids = _graphs.TryGetValue((tenantId, userId), out var memories)
                ? memories.Keys.Where(id => after is null || string.CompareOrdinal(id, after) > 0)
                    .Order(StringComparer.Ordinal).Take(limit).ToList()
                : [];
            return Task.FromResult(ids);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListUserIdsAsync(string tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<string> ids = _graphs.Keys.Where(key => key.Tenant == tenantId).Select(key => key.User)
                .Where(id => after is null || string.CompareOrdinal(id, after) > 0)
                .Order(StringComparer.Ordinal).Take(limit).ToList();
            return Task.FromResult(ids);
        }
    }

    // ---------------------------------------------------------------- reads

    /// <inheritdoc />
    public Task<IReadOnlyList<MemoryGraphRecord>> LoadUserAsync(string tenantId, string userId, int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<MemoryGraphRecord> records = _graphs.TryGetValue((tenantId, userId), out var memories)
                ? memories.Values.OrderByDescending(record => record.Node.CreatedAt).ThenBy(record => record.Node.Id, StringComparer.Ordinal).Take(limit).ToList()
                : [];
            return Task.FromResult(records);
        }
    }

    /// <inheritdoc />
    public Task<MemoryGraphRecord?> LoadMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_graphs.TryGetValue((tenantId, userId), out var memories) ? memories.GetValueOrDefault(memoryId) : null);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MemoryGraphUserCount>> ListUsersAsync(
        string tenantId, string? query, int limit, int offset, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<MemoryGraphUserCount> users = _graphs
                .Where(pair => pair.Key.Tenant == tenantId
                               && (string.IsNullOrWhiteSpace(query) || pair.Key.User.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)))
                .OrderBy(pair => pair.Key.User, StringComparer.Ordinal)
                .Skip(Math.Max(0, offset)).Take(Math.Max(0, limit))
                .Select(pair =>
                {
                    var records = pair.Value.Values.ToList();
                    return new MemoryGraphUserCount(
                        pair.Key.User,
                        records.Count,
                        records.SelectMany(record => record.Entities.Select(entity => entity.Id)).Distinct(StringComparer.Ordinal).Count(),
                        records.SelectMany(record => record.Relations.Select(relation => $"{relation.SourceId}|{relation.Type}|{relation.TargetId}|{relation.Polarity}")).Distinct(StringComparer.Ordinal).Count());
                })
                .ToList();
            return Task.FromResult(users);
        }
    }

    /// <inheritdoc />
    public Task<MemoryGraphView> GetGraphAsync(
        string tenantId, string userId, MemoryGraphFilter filter, MemoryGraphLimits limits, CancellationToken cancellationToken)
        => _explorer.GetGraphAsync(tenantId, userId, filter, limits, cancellationToken);

    /// <inheritdoc />
    public Task<MemoryGraphNodeDetail?> GetNodeAsync(
        string tenantId, string userId, string nodeId, int neighbourLimit, int evidenceLimit, CancellationToken cancellationToken)
        => _explorer.GetNodeAsync(tenantId, userId, nodeId, neighbourLimit, evidenceLimit, cancellationToken);

    /// <inheritdoc />
    public Task<MemoryGraphMemoryDetail?> GetMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
        => _explorer.GetMemoryAsync(tenantId, userId, memoryId, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<MemoryGraphMemoryDetail>> ExportUserAsync(string tenantId, string userId, int limit, CancellationToken cancellationToken)
        => _explorer.ExportUserAsync(tenantId, userId, limit, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<MemoryGraphRecallHit>> FindRelatedMemoriesAsync(
        string tenantId, string userId, string query, int limit, CancellationToken cancellationToken)
        => _explorer.FindRelatedMemoriesAsync(tenantId, userId, query, limit, cancellationToken);
}
