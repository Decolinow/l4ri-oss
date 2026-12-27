using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Text.RegularExpressions;

namespace Lari.AI.Persistence.MongoDB.Auditing;

/// <summary>
/// MongoDB-backed <see cref="ISecurityAuditStore"/> over the <c>security_audit_log</c> collection. Entries are only inserted and
/// read; the only update clears a person's copied name on erasure, and nothing is deleted. Every read filters by tenant.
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

    private readonly IUserAccessStore? _users;

    /// <summary>Binds the store so that each entry also keeps the display name its user has in <paramref name="users"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    /// <param name="users">Where the display names are read from.</param>
    public MongoSecurityAuditStore(IMongoDatabase database, IUserAccessStore users) : this(database) => _users = users;

    /// <inheritdoc/>
    public async ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var builder = Builders<SecurityAuditEntry>.Filter;
        var result = await _entries.UpdateManyAsync(
            builder.Eq(value => value.TenantId, tenantId) & builder.Eq(value => value.UserId, userId) & builder.Ne(value => value.ActorName, null),
            Builders<SecurityAuditEntry>.Update.Set(value => value.ActorName, null),
            cancellationToken: cancellationToken);
        return result.ModifiedCount;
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
        entry = await entry.WithActorNameAsync(_users, cancellationToken);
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

    /// <inheritdoc/>
    /// <remarks>Counted by the database over the (tenant, timestamp) index.</remarks>
    public async ValueTask<long?> CountAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        var builder = Builders<SecurityAuditEntry>.Filter;
        var filter = builder.Eq(value => value.TenantId, tenantId);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            filter &= builder.Eq(value => value.UserId, userId);
        }

        return await _entries.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Keyset page ordered by (timestamp, id) descending, strictly after the cursor; <c>userId</c> is only applied when it is not blank.</remarks>
    public async ValueTask<IReadOnlyList<SecurityAuditEntry>> ListPageAsync(
        string tenantId,
        string? userId,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var builder = Builders<SecurityAuditEntry>.Filter;
        var filter = builder.Eq(value => value.TenantId, tenantId);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            filter &= builder.Eq(value => value.UserId, userId);
        }

        if (after is not null)
        {
            filter &= builder.Lte(value => value.Timestamp, after.Timestamp)
                & (builder.Lt(value => value.Timestamp, after.Timestamp)
                    | (builder.Eq(value => value.Timestamp, after.Timestamp) & builder.Lt(value => value.Id, after.Id)));
        }

        return await _entries.Find(filter)
            .Sort(Builders<SecurityAuditEntry>.Sort.Descending(value => value.Timestamp).Descending(value => value.Id))
            .Limit(pageSize)
            .ToListAsync(cancellationToken);
    }


    /// <inheritdoc/>
    /// <remarks>The database filters the whole trail of the tenant; same order and cursor as <see cref="ListPageAsync"/>.</remarks>
    public async ValueTask<IReadOnlyList<SecurityAuditEntry>> SearchPageAsync(
        string tenantId,
        SecurityAuditFilter filter,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var builder = Builders<SecurityAuditEntry>.Filter;
        var query = Query(tenantId, filter);
        if (after is not null)
        {
            query &= builder.Lt(value => value.Timestamp, after.Timestamp)
                | (builder.Eq(value => value.Timestamp, after.Timestamp) & builder.Lt(value => value.Id, after.Id));
        }

        return await _entries.Find(query)
            .Sort(Builders<SecurityAuditEntry>.Sort.Descending(value => value.Timestamp).Descending(value => value.Id))
            .Limit(pageSize)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<long?> CountMatchingAsync(string tenantId, SecurityAuditFilter filter, CancellationToken cancellationToken = default)
        => await _entries.CountDocumentsAsync(Query(tenantId, filter), cancellationToken: cancellationToken);

    private static FilterDefinition<SecurityAuditEntry> Query(string tenantId, SecurityAuditFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var builder = Builders<SecurityAuditEntry>.Filter;
        var query = builder.Eq(value => value.TenantId, tenantId);
        if (!string.IsNullOrWhiteSpace(filter.UserId)) query &= builder.Eq(value => value.UserId, filter.UserId);
        if (!string.IsNullOrWhiteSpace(filter.SourceIp)) query &= builder.Eq(value => value.SourceIp, filter.SourceIp.Trim().ToLowerInvariant());
        if (filter.From is { } from) query &= builder.Gte(value => value.Timestamp, from);
        if (filter.Before is { } before) query &= builder.Lt(value => value.Timestamp, before);
        if (filter.Action is { } action) query &= builder.Eq(value => value.Action, action);
        else
        {
            if (filter.ExcludeSignIns) query &= builder.Nin(value => value.Action, SecurityAuditFilter.SignInActions);
            if (filter.ExcludeViews) query &= builder.Nin(value => value.Action, SecurityAuditFilter.ViewActions);
        }
        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            var pattern = new BsonRegularExpression(Regex.Escape(filter.Text.Trim()), "i");
            var text = builder.Regex(value => value.Identifier, pattern) | builder.Regex(value => value.Detail, pattern);
            if (filter.TextActions.Count > 0) text |= builder.In(value => value.Action, filter.TextActions);
            query &= text;
        }

        return query;
    }
}
