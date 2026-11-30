using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>
/// Durable <see cref="IBudgetReservationStore"/> in the <c>budget_holds</c> collection: one document per tenant
/// <c>{ _id: tenant, version, holds: [ { id, user, agent, unit, currency, amount, expiresAt } ], expireAt }</c>. The bundled MongoDB is a
/// single node without a replica set, so there are no multi-document transactions and the check and the hold must be one document
/// operation: <see cref="TryHoldAsync"/> reads the document, drops the expired holds, evaluates the constraints in memory with
/// <see cref="BudgetHoldEvaluator"/> and writes with a compare-and-set on <c>version</c>; a lost race (another replica wrote first) retries the
/// loop with jitter, at most <see cref="MaxAttempts"/> times, then throws <see cref="TimeoutException"/>. A TTL index on <c>expireAt</c> (the
/// latest hold expiry plus five minutes) removes the documents of idle tenants.
/// </summary>
public sealed class MongoBudgetReservationStore : IBudgetReservationStore, IMongoCollectionMigration
{
    private const string CollectionName = "budget_holds";
    private const int MaxAttempts = 8;
    private static readonly TimeSpan DocumentGrace = TimeSpan.FromMinutes(5);

    private readonly IMongoCollection<BsonDocument> _documents;
    private readonly TimeProvider _clock;
    private readonly int _maxPerTenant;

    /// <summary>Binds the store to the <c>budget_holds</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    /// <param name="settings">Caps the number of live holds per tenant (<c>MaxPerTenant</c>); <see cref="BudgetHoldStoreSettings.Default"/> when <see langword="null"/>.</param>
    /// <param name="clock">Time source used to drop expired holds; defaults to <see cref="TimeProvider.System"/>.</param>
    public MongoBudgetReservationStore(IMongoDatabase database, BudgetHoldStoreSettings? settings = null, TimeProvider? clock = null)
    {
        _documents = database.GetCollection<BsonDocument>(CollectionName);
        _clock = clock ?? TimeProvider.System;
        _maxPerTenant = (settings ?? BudgetHoldStoreSettings.Default).MaxPerTenant;
    }

    /// <inheritdoc/>
    /// <remarks>Creates a TTL index (<c>ix_budget_holds_expiry</c>) on <c>expireAt</c> that removes idle tenant documents.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
        => await _documents.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("expireAt"),
                new CreateIndexOptions { ExpireAfter = TimeSpan.Zero, Name = "ix_budget_holds_expiry" }),
            cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    /// <remarks>Evaluates the hold against the tenant's live holds and, when accepted, stores it with a version compare-and-set. Throws <see cref="LariException"/> (<c>BudgetExceeded</c>) when the tenant already has the maximum number of live holds, and <see cref="TimeoutException"/> when the document stays contended after the retries.</remarks>
    public async ValueTask<BudgetHoldResult> TryHoldAsync(
        BudgetHold hold,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hold);
        ArgumentNullException.ThrowIfNull(constraints);
        var normalized = hold with { Currency = BudgetHoldEvaluator.NormalizeCurrency(hold.Unit, hold.Currency) };
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var document = await _documents
                .Find(Builders<BsonDocument>.Filter.Eq("_id", normalized.TenantId))
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var version = document?.GetValue("version", 0L).ToInt64() ?? 0L;
            var now = _clock.GetUtcNow();
            var live = document is null
                ? []
                : document["holds"].AsBsonArray.Select(item => Read(normalized.TenantId, item.AsBsonDocument)).Where(item => item.ExpiresAt > now).ToList();

            var result = BudgetHoldEvaluator.Evaluate(live, normalized, constraints, mode, minimum);
            if (!result.Accepted)
            {
                return result;
            }

            if (live.Count >= _maxPerTenant)
            {
                throw new LariException(
                    LariErrorCategory.BudgetExceeded,
                    $"Too many model calls are in flight for this tenant ({_maxPerTenant} holds); the call is not sent. Try again when running calls finish.");
            }

            live.Add(normalized with { Amount = result.Granted });
            var holds = new BsonArray(live.Select(Write));
            var expireAt = live.Max(item => item.ExpiresAt).UtcDateTime + DocumentGrace;
            if (await WriteAsync(normalized.TenantId, document is null, version, holds, expireAt, cancellationToken).ConfigureAwait(false))
            {
                return result;
            }

            await Task.Delay(Random.Shared.Next(2, 12 + attempt * 6), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("The budget hold could not be stored: the tenant's hold document stayed contended.");
    }

    private async Task<bool> WriteAsync(string tenantId, bool insert, long version, BsonArray holds, DateTime expireAt, CancellationToken cancellationToken)
    {
        if (insert)
        {
            try
            {
                await _documents.InsertOneAsync(
                    new BsonDocument { { "_id", tenantId }, { "version", 1L }, { "holds", holds }, { "expireAt", new BsonDateTime(expireAt) } },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                // Another replica created the tenant's document first: read it and decide again.
                return false;
            }
        }

        var updated = await _documents.FindOneAndUpdateAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id", tenantId),
                Builders<BsonDocument>.Filter.Eq("version", version)),
            Builders<BsonDocument>.Update.Set("holds", holds).Set("expireAt", new BsonDateTime(expireAt)).Inc("version", 1L),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return updated is not null;
    }

    /// <inheritdoc/>
    /// <remarks>Pulls the hold from the tenant document; releasing an unknown hold or tenant is a no-op.</remarks>
    public async ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default)
        => await _documents.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", tenantId),
            Builders<BsonDocument>.Update
                .PullFilter("holds", Builders<BsonDocument>.Filter.Eq("id", holdId.ToString("D")))
                .Inc("version", 1L),
            cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    /// <remarks>Moves the hold's expiry forward only: a hold whose stored expiry is not earlier than <paramref name="expiresAt"/> is left unchanged.</remarks>
    public async ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        var expiry = new BsonDateTime(expiresAt.UtcDateTime);
        await _documents.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", tenantId),
            Builders<BsonDocument>.Update
                .Set("holds.$[hold].expiresAt", expiry)
                .Max("expireAt", new BsonDateTime(expiresAt.UtcDateTime + DocumentGrace))
                .Inc("version", 1L),
            new UpdateOptions
            {
                ArrayFilters =
                [
                    new BsonDocumentArrayFilterDefinition<BsonDocument>(new BsonDocument
                    {
                        { "hold.id", holdId.ToString("D") },
                        { "hold.expiresAt", new BsonDocument("$lt", expiry) }
                    })
                ]
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Sums the amount of the tenant's unexpired holds in the same unit and (normalized) currency that count towards the given user and agent.</remarks>
    public async ValueTask<decimal> SumLiveAsync(
        string tenantId,
        string? userId,
        string? agentId,
        BudgetHoldUnit unit,
        string currency,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var normalized = BudgetHoldEvaluator.NormalizeCurrency(unit, currency);
        var total = 0m;
        foreach (var hold in await ListLiveAsync(tenantId, now, cancellationToken).ConfigureAwait(false))
        {
            if (hold.Unit == unit
                && string.Equals(hold.Currency, normalized, StringComparison.Ordinal)
                && BudgetHoldEvaluator.Counts(userId, agentId, hold.UserId, hold.AgentId))
            {
                total += hold.Amount;
            }
        }

        return total;
    }

    /// <inheritdoc/>
    /// <remarks>Holds whose expiry is after <paramref name="now"/>; the document is read once and filtered in memory.</remarks>
    public async ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var document = await _documents
            .Find(Builders<BsonDocument>.Filter.Eq("_id", tenantId))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return document is null
            ? []
            : document["holds"].AsBsonArray.Select(item => Read(tenantId, item.AsBsonDocument)).Where(item => item.ExpiresAt > now).ToList();
    }

    private static BsonDocument Write(BudgetHold hold) => new()
    {
        { "id", hold.Id.ToString("D") },
        { "user", hold.UserId is null ? BsonNull.Value : hold.UserId },
        { "agent", hold.AgentId is null ? BsonNull.Value : hold.AgentId },
        { "unit", (int)hold.Unit },
        { "currency", hold.Currency },
        { "amount", new BsonDecimal128(hold.Amount) },
        { "expiresAt", new BsonDateTime(hold.ExpiresAt.UtcDateTime) }
    };

    private static BudgetHold Read(string tenantId, BsonDocument item) => new(
        Guid.Parse(item["id"].AsString),
        tenantId,
        item["user"].IsBsonNull ? null : item["user"].AsString,
        item["agent"].IsBsonNull ? null : item["agent"].AsString,
        (BudgetHoldUnit)item["unit"].ToInt32(),
        item["currency"].AsString,
        item["amount"].ToDecimal(),
        new DateTimeOffset(DateTime.SpecifyKind(item["expiresAt"].ToUniversalTime(), DateTimeKind.Utc)));
}
