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
/// operation: <see cref="TryHoldAsync"/> is one <c>findOneAndUpdate</c> whose pipeline drops the expired holds, applies the rule of
/// <see cref="BudgetHoldEvaluator"/> on the server and appends the hold only when it fits. The server serializes the writers of a document,
/// so callers that compete for one tenant wait their turn instead of losing a race and retrying. A TTL index on <c>expireAt</c> (the latest
/// hold expiry plus five minutes) removes the documents of idle tenants.
/// </summary>
public sealed class MongoBudgetReservationStore : IBudgetReservationStore, IMongoCollectionMigration
{
    private const string CollectionName = "budget_holds";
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
    /// <remarks>Checks and stores the hold in one atomic update of the tenant document, however many callers compete for it. Throws <see cref="LariException"/> (<c>BudgetExceeded</c>) when the tenant already has the maximum number of live holds. Cancelling after the update was sent may leave the hold stored until it expires or is released.</remarks>
    public async ValueTask<BudgetHoldResult> TryHoldAsync(
        BudgetHold hold,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hold);
        ArgumentNullException.ThrowIfNull(constraints);
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = hold with { Currency = BudgetHoldEvaluator.NormalizeCurrency(hold.Unit, hold.Currency) };
        var now = _clock.GetUtcNow();
        var attempt = Guid.NewGuid().ToString("N");

        var document = await _documents.FindOneAndUpdateAsync(
            Builders<BsonDocument>.Filter.Eq("_id", normalized.TenantId),
            Builders<BsonDocument>.Update.Pipeline(PipelineDefinition<BsonDocument, BsonDocument>.Create(
                HoldStages(normalized, constraints, mode, minimum, now, attempt))),
            new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
            cancellationToken).ConfigureAwait(false);

        // The server's decision is the one that counts: the hold is stored only when the document carries this attempt's mark, and then it is
        // the last one. The evaluator runs on the holds the decision saw, to report the room left or the constraint that refused.
        var stored = document.TryGetValue("write", out var mark) && mark.AsString == attempt;
        var holds = document["holds"].AsBsonArray.Select(item => Read(normalized.TenantId, item.AsBsonDocument)).ToList();
        var live = (stored ? holds.SkipLast(1) : holds).Where(item => item.ExpiresAt > now).ToList();
        var result = BudgetHoldEvaluator.Evaluate(live, normalized, constraints, mode, minimum);
        if (stored)
        {
            return new BudgetHoldResult(true, holds[^1].Amount, null, 0m) { RoomAfter = result.RoomAfter };
        }

        if (result.Accepted)
        {
            throw new LariException(
                LariErrorCategory.BudgetExceeded,
                $"Too many model calls are in flight for this tenant ({_maxPerTenant} holds); the call is not sent. Try again when running calls finish.");
        }

        return result;
    }

    // BudgetHoldEvaluator as an update pipeline. Caller strings go through $literal, so one that starts with "$" is not read as a field path.
    // A refused hold leaves the stored holds, version and expiry as they were.
    private IEnumerable<BsonDocument> HoldStages(
        BudgetHold hold,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum,
        DateTimeOffset now,
        string attempt)
    {
        var instant = new BsonDateTime(now.UtcDateTime);
        var amount = new BsonDecimal128(hold.Amount);
        var graceMilliseconds = (long)DocumentGrace.TotalMilliseconds;
        var rooms = constraints
            .Select((constraint, index) => Operator("$subtract", new BsonArray
            {
                new BsonDecimal128(constraint.Headroom),
                Operator("$arrayElemAt", new BsonArray { "$_helds", index })
            }))
            .ToList();

        BsonValue granted = amount;
        var conditions = new BsonArray();
        if (mode == BudgetHoldMode.Exact)
        {
            conditions.AddRange(rooms.Select(room => Operator("$lte", new BsonArray { amount, room })));
        }
        else if (rooms.Count > 0)
        {
            granted = Operator("$min", new BsonArray(rooms.Prepend<BsonValue>(amount)));
            conditions.Add(Operator("$gte", new BsonArray { "$_granted", new BsonDecimal128(0m) }));
            conditions.Add(Operator("$gte", new BsonArray { "$_granted", new BsonDecimal128(minimum) }));
        }

        conditions.Add(Operator("$lt", new BsonArray { Operator("$size", "$_live"), _maxPerTenant }));

        yield return Set(new BsonDocument("_live", Filter(
            Operator("$ifNull", new BsonArray { "$holds", new BsonArray() }),
            Operator("$gt", new BsonArray { "$$hold.expiresAt", instant }))));
        yield return Set(new BsonDocument("_helds", new BsonArray(constraints.Select(constraint => HeldFor(hold, constraint)))));
        yield return Set(new BsonDocument("_granted", granted));
        yield return Set(new BsonDocument("_write", Operator("$and", conditions)));

        var appended = Operator("$mergeObjects", new BsonArray { Literal(Write(hold)), new BsonDocument("amount", "$_granted") });
        yield return Set(new BsonDocument
        {
            { "holds", IfWritten(
                Operator("$concatArrays", new BsonArray { "$_live", new BsonArray { appended } }),
                Operator("$ifNull", new BsonArray { "$holds", new BsonArray() })) },
            { "version", IfWritten(
                Operator("$add", new BsonArray { Operator("$ifNull", new BsonArray { "$version", 0L }), 1L }),
                Operator("$ifNull", new BsonArray { "$version", 0L })) },
            { "write", IfWritten(Literal(attempt), Operator("$ifNull", new BsonArray { "$write", "$$REMOVE" })) }
        });
        yield return Set(new BsonDocument("expireAt", IfWritten(
            Operator("$add", new BsonArray { Operator("$max", "$holds.expiresAt"), graceMilliseconds }),
            Operator("$ifNull", new BsonArray { "$expireAt", new BsonDateTime(now.UtcDateTime + DocumentGrace) }))));
        yield return new BsonDocument("$unset", new BsonArray { "_live", "_helds", "_granted", "_write" });
    }

    private static BsonDocument HeldFor(BudgetHold hold, BudgetHoldConstraint constraint)
    {
        var counts = new BsonArray
        {
            Operator("$eq", new BsonArray { "$$hold.unit", (int)hold.Unit }),
            Operator("$eq", new BsonArray { "$$hold.currency", Literal(hold.Currency) })
        };
        if (constraint.UserId is not null)
        {
            counts.Add(Operator("$eq", new BsonArray { "$$hold.user", Literal(constraint.UserId) }));
        }

        if (constraint.AgentId is not null)
        {
            counts.Add(Operator("$eq", new BsonArray { "$$hold.agent", Literal(constraint.AgentId) }));
        }

        return Operator("$sum", Operator("$map", new BsonDocument
        {
            { "input", Filter("$_live", Operator("$and", counts)) },
            { "as", "hold" },
            { "in", "$$hold.amount" }
        }));
    }

    private static BsonDocument Operator(string name, BsonValue argument) => new(name, argument);

    private static BsonDocument Literal(BsonValue value) => Operator("$literal", value);

    private static BsonDocument Set(BsonDocument fields) => Operator("$set", fields);

    private static BsonDocument Filter(BsonValue input, BsonValue condition)
        => Operator("$filter", new BsonDocument { { "input", input }, { "as", "hold" }, { "cond", condition } });

    private static BsonDocument IfWritten(BsonValue then, BsonValue otherwise)
        => Operator("$cond", new BsonArray { "$_write", then, otherwise });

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
