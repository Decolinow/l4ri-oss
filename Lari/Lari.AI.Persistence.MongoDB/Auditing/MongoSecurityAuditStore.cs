using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Auditing;

/// <summary>
/// MongoDB-backed <see cref="ISecurityAuditStore"/> over the <c>security_audit_log</c> collection. Entries are only inserted and
/// read; the store never updates or deletes them. Every read filters by tenant.
/// </summary>
public sealed class MongoSecurityAuditStore : ISecurityAuditStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<SecurityAuditEntry> _entries;

    /// <summary>Binds the store to the <c>security_audit_log</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoSecurityAuditStore(IMongoDatabase database)
    {
        _entries = database.GetCollection<SecurityAuditEntry>("security_audit_log");
    }

    /// <inheritdoc/>
    /// <remarks>Creates a non-unique index on (tenant id, timestamp descending).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _entries.Indexes.CreateOneAsync(
            new CreateIndexModel<SecurityAuditEntry>(
                Builders<SecurityAuditEntry>.IndexKeys
                    .Ascending(value => value.TenantId)
                    .Descending(value => value.Timestamp)),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Inserts the entry as given; no deduplication.</remarks>
    public async ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default)
    {
        await _entries.InsertOneAsync(entry, null, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Newest first by timestamp; <c>userId</c> is only applied when it is not blank, and <c>limit</c> is raised to at least 1.</remarks>
    public async ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(
        string tenantId,
        string? userId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var filterBuilder = Builders<SecurityAuditEntry>.Filter;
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
}
