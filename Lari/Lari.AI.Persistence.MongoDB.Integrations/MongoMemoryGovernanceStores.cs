using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Integrations;

/// <summary>
/// MongoDB <see cref="IMemoryPolicyStore"/> over the <c>memory_policies</c> collection: one governance policy per tenant and
/// optional agent (a <c>null</c> agent id is the tenant-wide policy), enforced by a unique <c>(TenantId, AgentId)</c> index. The store
/// only holds the collection handle, so one instance is safe to share across threads.
/// </summary>
public sealed class MongoMemoryPolicyStore : IMemoryPolicyStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<MemoryGovernancePolicy> _policies;

    /// <summary>Binds the <c>memory_policies</c> collection of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the policy collection.</param>
    public MongoMemoryPolicyStore(IMongoDatabase database)
    {
        _policies = database.GetCollection<MemoryGovernancePolicy>("memory_policies");
    }

    /// <summary>Creates the unique <c>(TenantId, AgentId)</c> index on <c>memory_policies</c>.</summary>
    /// <param name="cancellationToken">Cancels the index creation call.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _policies.Indexes.CreateOneAsync(
            new CreateIndexModel<MemoryGovernancePolicy>(
                Builders<MemoryGovernancePolicy>.IndexKeys
                    .Ascending(value => value.TenantId)
                    .Ascending(value => value.AgentId),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Same as the overload with an agent id, using the tenant-wide policy only.</remarks>
    public async ValueTask<MemoryGovernancePolicy> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => await GetAsync(tenantId, agentId: null, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Looks up the agent's policy first (when an agent id is given), then the tenant-wide policy, and finally returns <see cref="MemoryGovernancePolicy.CreateDefault"/>; the default is not persisted.</remarks>
    public async ValueTask<MemoryGovernancePolicy> GetAsync(
        string tenantId,
        AgentId? agentId,
        CancellationToken cancellationToken = default)
    {
        if (agentId is not null)
        {
            var scoped = await _policies
                .Find(value => value.TenantId == tenantId && value.AgentId == agentId)
                .FirstOrDefaultAsync(cancellationToken);
            if (scoped is not null)
            {
                return scoped;
            }
        }

        return await _policies
            .Find(value => value.TenantId == tenantId && value.AgentId == null)
            .FirstOrDefaultAsync(cancellationToken)
            ?? MemoryGovernancePolicy.CreateDefault(tenantId);
    }

    /// <inheritdoc />
    /// <remarks>A replace-with-upsert keyed on tenant and agent id.</remarks>
    public async ValueTask UpsertAsync(
        MemoryGovernancePolicy policy,
        CancellationToken cancellationToken = default)
    {
        await _policies.ReplaceOneAsync(
            value => value.TenantId == policy.TenantId
                && value.AgentId == policy.AgentId,
            policy,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MemoryGovernancePolicy>> ListWithRetentionAsync(
        CancellationToken cancellationToken = default)
    {
        var matches = await _policies.Find(value => value.RetentionPeriod != null)
            .ToListAsync(cancellationToken);
        return matches;
    }
}

/// <summary>
/// MongoDB <see cref="IMemoryAuditStore"/> over the append-only <c>memory_audit_log</c> collection. Redaction and deletion
/// marking update entries in place (<c>Detail</c> and <c>DeletedAt</c>) so excerpts of memory content do not outlive the memory.
/// The store only holds the collection handle, so one instance is safe to share across threads.
/// </summary>
public sealed class MongoMemoryAuditStore : IMemoryAuditStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<MemoryAuditEntry> _entries;

    /// <summary>Binds the <c>memory_audit_log</c> collection of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the audit collection.</param>
    public MongoMemoryAuditStore(IMongoDatabase database)
    {
        _entries = database.GetCollection<MemoryAuditEntry>("memory_audit_log");
    }

    /// <summary>
    /// Creates the audit indexes: <c>(TenantId, Timestamp desc)</c> for listings; <c>(TenantId, MemoryId)</c> for the per-memory lookups;
    /// <c>(TenantId, Action, DeletedAt, Timestamp)</c> for the retention sweep; and <c>(TenantId, UserId, Action, DeletedAt, Timestamp desc)</c>
    /// for the memory map.
    /// </summary>
    /// <param name="cancellationToken">Cancels the index creation call.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _entries.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<MemoryAuditEntry>(
                    Builders<MemoryAuditEntry>.IndexKeys
                        .Ascending(value => value.TenantId)
                        .Descending(value => value.Timestamp)),
                // ListExpiredWritesAsync filters by
                // (TenantId, Action, DeletedAt == null, Timestamp < olderThan), but
                // the only index covered (TenantId, Timestamp) — Action/DeletedAt
                // weren't covered, so the scan widened as this append-heavy
                // collection grows. Equality fields first, range field last.
                // GetWriteEntryAsync and MarkDeletedAsync look a memory's write entries up by (TenantId, MemoryId).
                new CreateIndexModel<MemoryAuditEntry>(
                    Builders<MemoryAuditEntry>.IndexKeys
                        .Ascending(value => value.TenantId)
                        .Ascending(value => value.MemoryId)),
                new CreateIndexModel<MemoryAuditEntry>(
                    Builders<MemoryAuditEntry>.IndexKeys
                        .Ascending(value => value.TenantId)
                        .Ascending(value => value.Action)
                        .Ascending(value => value.DeletedAt)
                        .Ascending(value => value.Timestamp)),
                // The memory map reads the live writes of one user, newest first.
                new CreateIndexModel<MemoryAuditEntry>(
                    Builders<MemoryAuditEntry>.IndexKeys
                        .Ascending(value => value.TenantId)
                        .Ascending(value => value.UserId)
                        .Ascending(value => value.Action)
                        .Ascending(value => value.DeletedAt)
                        .Descending(value => value.Timestamp))
            ],
            cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>A plain insert of one document.</remarks>
    public async ValueTask RecordAsync(MemoryAuditEntry entry, CancellationToken cancellationToken = default)
    {
        await _entries.InsertOneAsync(entry, null, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Newest first; a blank <paramref name="userId"/> is treated as no user filter, and <paramref name="limit"/> is raised to at least 1.</remarks>
    public async ValueTask<IReadOnlyList<MemoryAuditEntry>> ListAsync(
        string tenantId,
        string? userId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var filterBuilder = Builders<MemoryAuditEntry>.Filter;
        var filter = filterBuilder.Eq(value => value.TenantId, tenantId);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            filter &= filterBuilder.Eq(value => value.UserId, userId);
        }

        var matches = await _entries.Find(filter)
            .SortByDescending(value => value.Timestamp)
            .Limit(Math.Max(1, limit))
            .ToListAsync(cancellationToken);
        return matches;
    }

    /// <inheritdoc />
    /// <remarks>Matches <c>Write</c> entries that are not yet marked deleted and are strictly older than <paramref name="olderThan"/>; the result is not ordered or capped.</remarks>
    public async ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesAsync(
        string tenantId,
        DateTimeOffset olderThan,
        CancellationToken cancellationToken = default)
    {
        var matches = await _entries.Find(value =>
                value.TenantId == tenantId
                && value.Action == MemoryAuditAction.Write
                && value.DeletedAt == null
                && value.Timestamp < olderThan)
            .ToListAsync(cancellationToken);
        return matches;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the newest live <c>Write</c> entries of the tenant (filtered by user, date range and keyset cursor in the database, newest
    /// first), at most <see cref="MemoryMapQueryEvaluator.MaximumScan"/> rows, and hands them to <see cref="MemoryMapQueryEvaluator"/>
    /// for the remaining filters, ordering and paging. The page reports when the scan hit the row cap.
    /// </remarks>
    public async ValueTask<MemoryMapPage> QueryLiveWritesAsync(
        string tenantId, MemoryMapQuery query, CancellationToken cancellationToken = default)
    {
        var (rows, scanTruncated) = await ScanLiveWritesAsync(tenantId, query, applyCursor: true, cancellationToken);
        return MemoryMapQueryEvaluator.Query(rows, tenantId, query, scanTruncated);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Grouping by user with only the tenant and date-range filters is answered by a MongoDB aggregation over every live write, with no row cap
    /// (groups ordered by count descending, then key ordinally). Any other query reads at most <see cref="MemoryMapQueryEvaluator.MaximumScan"/>
    /// rows, ignoring the cursor, and is counted by <see cref="MemoryMapQueryEvaluator"/>.
    /// </remarks>
    public async ValueTask<MemoryMapGroupResult> CountLiveWritesAsync(
        string tenantId, MemoryMapQuery query, MemoryMapGroupBy by, CancellationToken cancellationToken = default)
    {
        if (by == MemoryMapGroupBy.User && IsPlainUserCount(query))
        {
            // Counted by the database over every live memory of the tenant, not over the newest rows.
            var filterBuilder = Builders<MemoryAuditEntry>.Filter;
            var filter = filterBuilder.Eq(value => value.TenantId, tenantId)
                & filterBuilder.Eq(value => value.Action, MemoryAuditAction.Write)
                & filterBuilder.Eq(value => value.DeletedAt, null);
            if (query.From is { } from)
            {
                filter &= filterBuilder.Gte(value => value.Timestamp, from);
            }

            if (query.To is { } to)
            {
                filter &= filterBuilder.Lte(value => value.Timestamp, to);
            }

            var grouped = await _entries.Aggregate()
                .Match(filter)
                .Group(value => value.UserId, group => new { UserId = group.Key, Count = group.Count() })
                .ToListAsync(cancellationToken);
            return new MemoryMapGroupResult(
                grouped
                    .Select(item => new MemoryMapGroup(item.UserId, item.Count))
                    .OrderByDescending(item => item.Count)
                    .ThenBy(item => item.Key, StringComparer.Ordinal)
                    .ToArray());
        }

        var (rows, scanTruncated) = await ScanLiveWritesAsync(tenantId, query, applyCursor: false, cancellationToken);
        return MemoryMapQueryEvaluator.Count(rows, tenantId, query, by, scanTruncated);
    }

    private static bool IsPlainUserCount(MemoryMapQuery query)
        => string.IsNullOrWhiteSpace(query.UserId) && query.AgentId is null && string.IsNullOrWhiteSpace(query.Category)
            && (query.Tags is null || query.Tags.Count == 0) && string.IsNullOrWhiteSpace(query.Text);

    /// <summary>The newest live writes of the tenant (of the user, inside the date range and after the cursor when set), at most <see cref="MemoryMapQueryEvaluator.MaximumScan"/>; the evaluator applies the rest of the filters.</summary>
    private async Task<(List<MemoryAuditEntry> Rows, bool Truncated)> ScanLiveWritesAsync(
        string tenantId, MemoryMapQuery query, bool applyCursor, CancellationToken cancellationToken)
    {
        var filterBuilder = Builders<MemoryAuditEntry>.Filter;
        var filter = filterBuilder.Eq(value => value.TenantId, tenantId)
            & filterBuilder.Eq(value => value.Action, MemoryAuditAction.Write)
            & filterBuilder.Eq(value => value.DeletedAt, null);
        if (!string.IsNullOrWhiteSpace(query.UserId))
        {
            filter &= filterBuilder.Eq(value => value.UserId, query.UserId);
        }

        if (query.From is { } from)
        {
            filter &= filterBuilder.Gte(value => value.Timestamp, from);
        }

        if (query.To is { } to)
        {
            filter &= filterBuilder.Lte(value => value.Timestamp, to);
        }

        if (applyCursor && query.After is { } after)
        {
            filter &= filterBuilder.Or(
                filterBuilder.Lt(value => value.Timestamp, after.Timestamp),
                filterBuilder.And(
                    filterBuilder.Eq(value => value.Timestamp, after.Timestamp),
                    filterBuilder.Gt(value => value.MemoryId, after.MemoryId)));
        }

        // The order is the evaluator's and the cursor's: newest first, then memory id ascending. When the scan hits the row cap in a run of
        // equal timestamps, a different tie order would keep the wrong rows and the cursor (id greater than) would skip or repeat them.
        var rows = await _entries.Find(filter)
            .SortByDescending(value => value.Timestamp)
            .ThenBy(value => value.MemoryId)
            .Limit(MemoryMapQueryEvaluator.MaximumScan)
            .ToListAsync(cancellationToken);
        return (rows, rows.Count >= MemoryMapQueryEvaluator.MaximumScan);
    }

    /// <inheritdoc />
    /// <remarks>One <c>UpdateMany</c> over the tenant's live <c>Search</c> entries; the returned count is the number of documents actually modified.</remarks>
    public async ValueTask<int> RedactSearchDetailsAsync(
        string tenantId,
        string? userId,
        DateTimeOffset? olderThan,
        DateTimeOffset redactedAt,
        CancellationToken cancellationToken = default)
    {
        var filterBuilder = Builders<MemoryAuditEntry>.Filter;
        var filter = filterBuilder.Eq(value => value.TenantId, tenantId)
            & filterBuilder.Eq(value => value.Action, MemoryAuditAction.Search)
            & filterBuilder.Eq(value => value.DeletedAt, null);
        if (userId is not null)
        {
            filter &= filterBuilder.Eq(value => value.UserId, userId);
        }

        if (olderThan is { } cutoff)
        {
            filter &= filterBuilder.Lt(value => value.Timestamp, cutoff);
        }

        var update = Builders<MemoryAuditEntry>.Update
            .Set(value => value.DeletedAt, redactedAt)
            .Set(value => value.Detail, MemoryAuditEntry.RedactedSearchDetail);
        var result = await _entries.UpdateManyAsync(filter, update, cancellationToken: cancellationToken);
        return (int)result.ModifiedCount;
    }

    /// <inheritdoc />
    /// <remarks>Considers <c>Write</c> entries only, including ones already marked deleted, and returns the newest by timestamp.</remarks>
    public async ValueTask<MemoryAuditEntry?> GetWriteEntryAsync(
        string tenantId,
        string memoryId,
        CancellationToken cancellationToken = default)
        => await _entries
            .Find(value => value.TenantId == tenantId
                && value.MemoryId == memoryId
                && value.Action == MemoryAuditAction.Write)
            .SortByDescending(value => value.Timestamp)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>One <c>UpdateMany</c> over the memory's live <c>Write</c> entries; does nothing when there are none.</remarks>
    public async ValueTask MarkDeletedAsync(
        string tenantId,
        string memoryId,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken = default)
    {
        var update = Builders<MemoryAuditEntry>.Update
            .Set(value => value.DeletedAt, deletedAt)
            .Set(value => value.Detail, MemoryAuditEntry.DeletedDetail);
        await _entries.UpdateManyAsync(
            value => value.TenantId == tenantId
                && value.MemoryId == memoryId
                && value.Action == MemoryAuditAction.Write
                && value.DeletedAt == null,
            update,
            cancellationToken: cancellationToken);
    }
}
