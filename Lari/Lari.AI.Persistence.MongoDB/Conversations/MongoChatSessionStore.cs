using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.MongoDB.Migrations;
using Lari.AI.Persistence.MongoDB.Serialization;
using Lari.AI.Persistence.MongoDB.Shared;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Conversations;

/// <summary>
/// MongoDB-backed <see cref="IChatSessionStore"/> over <c>chat_sessions</c>; <see cref="DeleteAsync"/> also removes the session's rows in
/// <c>chat_messages</c> and its message counter. Every lookup is scoped by tenant. Idempotent reads and writes go through
/// <c>MongoResiliencePipelines.Transient</c>; the usage increments deliberately do not, because a repeated <c>$inc</c> could double-count.
/// </summary>
public sealed class MongoChatSessionStore : IChatSessionStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<ChatSession> _sessions;
    private readonly IMongoCollection<ChatMessageRecord> _messages;
    private readonly IMongoCollection<MongoChatStore.ChatMessageCounter> _counters;
    private readonly IMongoDatabase _database;
    private bool? _supportsTransactions;

    /// <summary>Binds the store to the <c>chat_sessions</c> and <c>chat_messages</c> collections and the message counter collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collections.</param>
    public MongoChatSessionStore(IMongoDatabase database)
    {
        _database = database;
        _sessions = database.GetCollection<ChatSession>("chat_sessions");
        _messages = database.GetCollection<ChatMessageRecord>("chat_messages");
        _counters = database.GetCollection<MongoChatStore.ChatMessageCounter>(MongoChatStore.ChatMessageCounter.CollectionName);
    }

    /// <inheritdoc/>
    /// <remarks>Creates indexes on (tenant, created descending), (tenant, user, created descending) for per-user listings, and <c>ix_tenant_created_id_desc</c> on (tenant, created descending, id descending) for keyset paging.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        // ListAsync's userId filter wasn't covered
        // by any index — only (TenantId, CreatedAt) existed, so a per-user
        // session listing scanned every session in the tenant. This compound
        // index covers the (TenantId, UserId) equality prefix and the
        // CreatedAt sort together.
        await _sessions.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<ChatSession>(
                    Builders<ChatSession>.IndexKeys
                        .Ascending(session => session.TenantId)
                        .Descending(session => session.CreatedAt)),
                new CreateIndexModel<ChatSession>(
                    Builders<ChatSession>.IndexKeys
                        .Ascending(session => session.TenantId)
                        .Ascending(session => session.UserId)
                        .Descending(session => session.CreatedAt)),
                // Keyset paging of the usage analytics report: (tenant, created, id) descending.
                new CreateIndexModel<ChatSession>(
                    Builders<ChatSession>.IndexKeys
                        .Ascending(session => session.TenantId)
                        .Descending(session => session.CreatedAt)
                        .Descending(session => session.Id),
                    new CreateIndexOptions { Name = "ix_tenant_created_id_desc" })
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Retried on transient Mongo failures.</remarks>
    // reads are naturally safe to retry — a
    // transient network blip during a Find can simply be redone with no risk
    // of double-applying anything.
    public async ValueTask<ChatSession?> GetAsync(
        Guid sessionId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.Find(session => session.Id == sessionId && session.TenantId == tenantId)
                .FirstOrDefaultAsync(ct),
            cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Newest first by creation time; returns an empty list without querying when <paramref name="limit"/> is not positive. The optional user and time bounds are inclusive.</remarks>
    public async ValueTask<IReadOnlyList<ChatSession>> ListAsync(
        string tenantId,
        string? userId = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Array.Empty<ChatSession>();
        }

        var builder = Builders<ChatSession>.Filter;
        var filter = builder.Eq(s => s.TenantId, tenantId);

        if (userId != null) filter &= builder.Eq(s => s.UserId, userId);
        if (since.HasValue) filter &= builder.Gte(s => s.CreatedAt, since.Value);
        if (until.HasValue) filter &= builder.Lte(s => s.CreatedAt, until.Value);

        return await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.Find(filter)
                .Sort(Builders<ChatSession>.Sort.Descending(session => session.CreatedAt).Descending(session => session.Id))
                .Skip(offset)
                .Limit(limit)
                .ToListAsync(ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Keyset page ordered by (creation time, id) descending; throws <see cref="ArgumentOutOfRangeException"/> when <paramref name="pageSize"/> is less than 1.</remarks>
    public async ValueTask<IReadOnlyList<ChatSession>> ListPageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? until,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        return await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.Find(BuildPageFilter(tenantId, since, until, after))
                .Sort(Builders<ChatSession>.Sort.Descending(session => session.CreatedAt).Descending(session => session.Id))
                .Limit(pageSize)
                .ToListAsync(ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Keyset page of one user's sessions ordered by (creation time, id) descending; served by the (tenant, user, created) index.</remarks>
    public async ValueTask<IReadOnlyList<ChatSession>> ListUserPageAsync(
        string tenantId,
        string userId,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var filter = BuildPageFilter(tenantId, null, null, after) & Builders<ChatSession>.Filter.Eq(s => s.UserId, userId);
        return await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.Find(filter)
                .Sort(Builders<ChatSession>.Sort.Descending(session => session.CreatedAt).Descending(session => session.Id))
                .Limit(pageSize)
                .ToListAsync(ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Keyset page served by the (tenant, user, created) index, filtered on the pinned and archived dates.</remarks>
    public async ValueTask<IReadOnlyList<ChatSession>> ListUserSectionPageAsync(
        string tenantId,
        string userId,
        bool pinned,
        bool archived,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var builder = Builders<ChatSession>.Filter;
        // Equality with null also matches the sessions stored before the two dates existed.
        var filter = BuildPageFilter(tenantId, null, null, after)
            & builder.Eq(s => s.UserId, userId)
            & (pinned ? builder.Ne(s => s.PinnedAt, null) : builder.Eq(s => s.PinnedAt, null))
            & (archived ? builder.Ne(s => s.ArchivedAt, null) : builder.Eq(s => s.ArchivedAt, null));
        return await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.Find(filter)
                .Sort(Builders<ChatSession>.Sort.Descending(session => session.CreatedAt).Descending(session => session.Id))
                .Limit(pageSize)
                .ToListAsync(ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>One <c>FindOneAndUpdate</c> of the pinned and archived dates only, so it cannot lose a concurrent usage increment.</remarks>
    public async ValueTask<ChatSession?> SetListStateAsync(
        Guid sessionId,
        string tenantId,
        bool? pinned,
        bool? archived,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var update = Builders<ChatSession>.Update;
        var changes = new List<UpdateDefinition<ChatSession>>(2);
        if (archived == true)
        {
            changes.Add(update.Set(s => s.ArchivedAt, now));
            changes.Add(update.Set(s => s.PinnedAt, null));
        }
        else if (pinned == true)
        {
            changes.Add(update.Set(s => s.PinnedAt, now));
            changes.Add(update.Set(s => s.ArchivedAt, null));
        }
        else
        {
            if (pinned == false) changes.Add(update.Set(s => s.PinnedAt, null));
            if (archived == false) changes.Add(update.Set(s => s.ArchivedAt, null));
        }

        if (changes.Count == 0)
        {
            return await GetAsync(sessionId, tenantId, cancellationToken);
        }

        return await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.FindOneAndUpdateAsync<ChatSession>(
                session => session.Id == sessionId && session.TenantId == tenantId,
                update.Combine(changes),
                new FindOneAndUpdateOptions<ChatSession> { ReturnDocument = ReturnDocument.After },
                ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>One update of the entry of that run only.</remarks>
    public async ValueTask<bool> SetAnswerFeedbackAsync(
        Guid sessionId,
        string tenantId,
        Guid runId,
        string? rating,
        CancellationToken cancellationToken = default)
    {
        var field = $"{nameof(ChatSession.AnswerFeedback)}.{runId:N}";
        var update = rating is null
            ? Builders<ChatSession>.Update.Unset(field)
            : Builders<ChatSession>.Update.Set(field, rating);
        var result = await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.UpdateOneAsync(
                session => session.Id == sessionId && session.TenantId == tenantId, update, cancellationToken: ct),
            cancellationToken);
        return result.MatchedCount > 0;
    }

    /// <summary>The keyset predicate: the window, then strictly after the cursor in <c>(CreatedAt, Id)</c> descending order.</summary>
    public static FilterDefinition<ChatSession> BuildPageFilter(
        string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after)
    {
        var builder = Builders<ChatSession>.Filter;
        var filter = builder.Eq(s => s.TenantId, tenantId);
        if (since.HasValue) filter &= builder.Gte(s => s.CreatedAt, since.Value);
        if (until.HasValue) filter &= builder.Lte(s => s.CreatedAt, until.Value);
        if (after is not null)
        {
            filter &= builder.Lte(s => s.CreatedAt, after.Timestamp)
                & (builder.Lt(s => s.CreatedAt, after.Timestamp)
                    | (builder.Eq(s => s.CreatedAt, after.Timestamp) & builder.Lt(s => s.Id, after.Id)));
        }

        return filter;
    }

    /// <inheritdoc/>
    /// <remarks>Counts the tenant's sessions created inside the half-open window, grouped in the database into rollup rows.</remarks>
    public async ValueTask<IReadOnlyList<UsageRollupRow>> CountCreatedAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        CancellationToken cancellationToken = default)
    {
        // The window is a comparison of the whole CreatedAt field, which ix_tenant_created_id_desc serves.
        var builder = Builders<ChatSession>.Filter;
        var filter = builder.Eq(s => s.TenantId, tenantId) & builder.Gte(s => s.CreatedAt, since) & builder.Lt(s => s.CreatedAt, untilExclusive);
        using var cursor = await _sessions.AggregateAsync(
            MongoUsagePipelines.Build(filter, [MongoUsagePipelines.SessionsGroup()]), new AggregateOptions { AllowDiskUse = true }, cancellationToken);
        var groups = await cursor.ToListAsync(cancellationToken);
        return UsageRollupFold.Ordered(groups.Select(group => MongoUsagePipelines.ReadSessionsRow(tenantId, group)));
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the session matching both id and tenant, inserting it when absent. A session id that already exists under another tenant is rejected by the duplicate key and surfaced as <see cref="UnauthorizedAccessException"/>.</remarks>
    public async ValueTask UpsertAsync(
        ChatSession session,
        CancellationToken cancellationToken = default)
    {
        // the tenant-ownership check used to be a
        // separate Find followed by ReplaceOneAsync — a TOCTOU window where a
        // concurrent write between the two calls could slip through. Matching
        // TenantId in the replace filter itself makes the check atomic: if an
        // existing document has a different tenant, the filter simply doesn't
        // match it, so upsert=true attempts to *insert* a document with the same
        // `_id` — which the implicit unique index on `_id` rejects with a
        // duplicate-key error, converted below to the same exception type this
        // method has always thrown.
        // ReplaceOneAsync with the full replacement document is safe to
        // retry — reapplying the same replacement is idempotent (the result
        // only depends on the input document, not on any prior state). A
        // duplicate-key error is deliberately
        // not in MongoResiliencePipelines.Transient's handled set, so it still
        // propagates immediately without being retried.
        try
        {
            await MongoResiliencePipelines.Transient.ExecuteAsync(
                async ct => await _sessions.ReplaceOneAsync(
                    current => current.Id == session.Id && current.TenantId == session.TenantId,
                    session,
                    new ReplaceOptions { IsUpsert = true },
                    ct),
                cancellationToken);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new UnauthorizedAccessException(
                "The session belongs to another tenant and cannot be overwritten.", ex);
        }
    }

    /// <inheritdoc/>
    /// <remarks>One guarded push, so the check and the write are atomic. The skill key is trimmed and lower-cased. When <paramref name="maxActive"/> is not positive nothing is pushed and the outcome is derived from the stored session (so the result is never <see cref="SkillActivationOutcome.Activated"/>).</remarks>
    public async ValueTask<SkillActivationOutcome> ActivateSkillAsync(
        Guid sessionId,
        string tenantId,
        SessionSkillActivation activation,
        int maxActive,
        CancellationToken cancellationToken = default)
    {
        // One guarded push: the filter holds the three conditions (the session is the tenant's, the agent does not have the key yet,
        // the list has a free slot), so the check and the write cannot be separated by a concurrent activation, on this node or another.
        // The guard makes a retry harmless: a repeated push finds the entry and changes nothing. Keys are stored lower case (catalog keys
        // are), so the comparison needs no collation.
        var agentGuid = activation.AgentId.Value;
        var key = activation.SkillKey.Trim().ToLowerInvariant();
        var entry = activation with { SkillKey = key };
        if (maxActive > 0)
        {
            var filter = Builders<ChatSession>.Filter.And(
                Builders<ChatSession>.Filter.Eq(session => session.Id, sessionId),
                Builders<ChatSession>.Filter.Eq(session => session.TenantId, tenantId),
                Builders<ChatSession>.Filter.Not(Builders<ChatSession>.Filter.ElemMatch(
                    session => session.ActiveSkills,
                    skill => skill.AgentId.Value == agentGuid && skill.SkillKey == key)),
                Builders<ChatSession>.Filter.Exists($"{nameof(ChatSession.ActiveSkills)}.{maxActive - 1}", false));
            var result = await MongoResiliencePipelines.Transient.ExecuteAsync(
                async ct => await _sessions.UpdateOneAsync(
                    filter,
                    Builders<ChatSession>.Update.Push(session => session.ActiveSkills, entry),
                    cancellationToken: ct),
                cancellationToken);
            if (result.ModifiedCount > 0)
            {
                return SkillActivationOutcome.Activated;
            }
        }

        var current = await GetAsync(sessionId, tenantId, cancellationToken);
        if (current is null)
        {
            return SkillActivationOutcome.SessionNotFound;
        }

        return current.ActiveSkills.Any(skill => SessionSkillMatch.Same(skill, activation.AgentId, key))
            ? SkillActivationOutcome.AlreadyActive
            : SkillActivationOutcome.LimitReached;
    }

    /// <inheritdoc/>
    /// <remarks>Pulls the agent's entries whose (trimmed, lower-cased) key is listed; does nothing when <paramref name="skillKeys"/> is empty.</remarks>
    public async ValueTask RemoveActiveSkillsAsync(
        Guid sessionId,
        string tenantId,
        AgentId agentId,
        IReadOnlyCollection<string> skillKeys,
        CancellationToken cancellationToken = default)
    {
        if (skillKeys.Count == 0)
        {
            return;
        }

        var agentGuid = agentId.Value;
        var keys = skillKeys.Select(key => key.Trim().ToLowerInvariant()).ToList();
        await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.UpdateOneAsync(
                session => session.Id == sessionId && session.TenantId == tenantId,
                Builders<ChatSession>.Update.PullFilter(
                    session => session.ActiveSkills,
                    skill => skill.AgentId.Value == agentGuid && keys.Contains(skill.SkillKey)),
                cancellationToken: ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Sets only the title, so concurrent usage increments are never overwritten; returns the updated session or <see langword="null"/>.</remarks>
    public async ValueTask<ChatSession?> RenameAsync(
        Guid sessionId,
        string tenantId,
        string? title,
        CancellationToken cancellationToken = default)
    {
        // A $set of the title alone, so a rename never overwrites the usage totals a running turn increments. It is idempotent,
        // so it can go through the transient-retry pipeline.
        return await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.FindOneAndUpdateAsync(
                session => session.Id == sessionId && session.TenantId == tenantId,
                Builders<ChatSession>.Update.Set(session => session.Title, title),
                new FindOneAndUpdateOptions<ChatSession> { ReturnDocument = ReturnDocument.After },
                ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Atomic <c>$inc</c> of the session totals and of the per-model entry keyed <c>{provider}|{modelId}</c> (percent-encoded as a field name, so dots in a model id are kept), returning the updated session. Not retried at the application level, so a transient failure surfaces to the caller instead of risking a double count.</remarks>
    public async ValueTask<ChatSession?> IncrementUsageAsync(
        Guid sessionId,
        string tenantId,
        string provider,
        string modelId,
        TokenUsage usageDelta,
        decimal costDelta,
        string? currency,
        CancellationToken cancellationToken = default)
    {
        // atomic $inc via FindOneAndUpdate instead
        // of the previous Get-then-full-document-ReplaceOne pattern — concurrent
        // commits to the same session (parallel runs/tool calls, including across
        // separate app instances, which an in-process lock cannot coordinate)
        // can no longer lose one side's update. The per-model breakdown entry is
        // keyed by "{provider}|{modelId}"; its Provider/ModelId string fields are
        // (idempotently) $set on every call so the subdocument is well-formed
        // even the first time this model is seen for the session — $inc alone
        // would create a subdocument with only the numeric leaves populated.
        var modelKey = ModelUsageMapSerializer.FieldName($"{provider}|{modelId}");
        var update = Builders<ChatSession>.Update
            .Inc(s => s.TotalUsage.InputTokens, usageDelta.InputTokens)
            .Inc(s => s.TotalUsage.OutputTokens, usageDelta.OutputTokens)
            .Inc(s => s.TotalUsage.CacheReadTokens, usageDelta.CacheReadTokens ?? 0)
            .Inc(s => s.TotalUsage.CacheWriteTokens, usageDelta.CacheWriteTokens ?? 0)
            .Inc(s => s.TotalCost, costDelta)
            .Inc($"ModelUsage.{modelKey}.Tokens.InputTokens", usageDelta.InputTokens)
            .Inc($"ModelUsage.{modelKey}.Tokens.OutputTokens", usageDelta.OutputTokens)
            .Inc($"ModelUsage.{modelKey}.Tokens.CacheReadTokens", usageDelta.CacheReadTokens ?? 0)
            .Inc($"ModelUsage.{modelKey}.Tokens.CacheWriteTokens", usageDelta.CacheWriteTokens ?? 0)
            .Inc($"ModelUsage.{modelKey}.Cost", costDelta)
            .Set($"ModelUsage.{modelKey}.Provider", provider)
            .Set($"ModelUsage.{modelKey}.ModelId", modelId);

        if (currency is not null)
        {
            update = update.Set(s => s.Currency, currency);
        }

        // deliberately NOT wrapped in MongoResiliencePipelines.Transient.
        // Unlike the other methods here, a $inc is not safe to retry at the
        // application level: MongoDB's own built-in retryable-writes already
        // gives this call one safe, server-deduplicated retry (matched by an
        // internal transaction number) if the client never saw the response —
        // but a *second*, application-level retry issued as a brand new driver
        // call would get a new transaction number and would not be recognized
        // as a duplicate of the first, so if the original write actually
        // committed despite the client seeing a transient error, retrying here
        // could double-apply the increment. For a token/cost ledger, silently
        // risking a double count is worse than occasionally surfacing a
        // transient error to the caller.
        return await _sessions.FindOneAndUpdateAsync(
            session => session.Id == sessionId && session.TenantId == tenantId,
            update,
            new FindOneAndUpdateOptions<ChatSession> { ReturnDocument = ReturnDocument.After },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Atomic <c>$inc</c> of the per-model unpriced call counter; not retried at the application level, like <see cref="IncrementUsageAsync"/>.</remarks>
    public async ValueTask IncrementUnpricedCallsAsync(
        Guid sessionId,
        string tenantId,
        string provider,
        string modelId,
        int calls = 1,
        CancellationToken cancellationToken = default)
    {
        // Atomic $inc like IncrementUsageAsync, and for the same reason not retried at the application level.
        var modelKey = ModelUsageMapSerializer.FieldName($"{provider}|{modelId}");
        var update = Builders<ChatSession>.Update
            .Inc($"ModelUsage.{modelKey}.UnpricedCalls", calls)
            // Create the token counts too: an entry written by this call alone must still read back with Tokens set.
            .Inc($"ModelUsage.{modelKey}.Tokens.InputTokens", 0)
            .Inc($"ModelUsage.{modelKey}.Tokens.OutputTokens", 0)
            .Set($"ModelUsage.{modelKey}.Provider", provider)
            .Set($"ModelUsage.{modelKey}.ModelId", modelId);
        await _sessions.UpdateOneAsync(
            session => session.Id == sessionId && session.TenantId == tenantId,
            update,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// On a replica set or a sharded cluster the messages, the session and the message counter go in one transaction, so a failure leaves
    /// all of it in place. On a standalone server, which has no transactions, the same steps run one after the other and the delete is
    /// idempotent and retryable (messages, then session, then counter; see <see cref="DeleteInStepsAsync"/>). Messages of a session not
    /// owned by the tenant are limited to the tenant's own rows.
    /// </remarks>
    public async ValueTask DeleteAsync(
        Guid sessionId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (await SupportsTransactionsAsync(cancellationToken))
        {
            await MongoResiliencePipelines.Transient.ExecuteAsync(
                async ct =>
                {
                    using var session = await _sessions.Database.Client.StartSessionAsync(cancellationToken: ct);
                    await session.WithTransactionAsync(
                        async (handle, token) =>
                        {
                            var owns = await _sessions.Find(handle, s => s.Id == sessionId && s.TenantId == tenantId).AnyAsync(token);
                            if (owns)
                            {
                                await _messages.DeleteManyAsync(handle, message => message.SessionId == sessionId, cancellationToken: token);
                            }
                            else
                            {
                                await _messages.DeleteManyAsync(
                                    handle, message => message.SessionId == sessionId && message.TenantId == tenantId, cancellationToken: token);
                            }

                            await _sessions.DeleteOneAsync(handle, s => s.Id == sessionId && s.TenantId == tenantId, cancellationToken: token);
                            if (!await _sessions.Find(handle, s => s.Id == sessionId).AnyAsync(token))
                            {
                                await _counters.DeleteOneAsync(handle, counter => counter.Id == sessionId, cancellationToken: token);
                            }

                            return true;
                        },
                        cancellationToken: ct);
                    return true;
                },
                cancellationToken);
            return;
        }

        await DeleteInStepsAsync(sessionId, tenantId, cancellationToken);
    }

    /// <summary>True when the server can run a multi-document transaction: a replica set member or a sharded cluster router.</summary>
    private async ValueTask<bool> SupportsTransactionsAsync(CancellationToken cancellationToken)
    {
        if (_supportsTransactions is { } known)
        {
            return known;
        }

        var hello = await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _database.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: ct),
            cancellationToken);
        var supported = hello.Contains("setName")
            || (hello.TryGetValue("msg", out var message) && message.IsString && message.AsString == "isdbgrid");
        _supportsTransactions = supported;
        return supported;
    }

    // The delete of a server without transactions is idempotent and self-repairing: children go first, the parent next,
    // the counter last, and every step can be retried. A failure before the parent delete leaves the parent in place, so a retry
    // finds it; a failure after it is repaired by the retry through the tenant-scoped message delete and the counter check.
    // Known race: a message appended after the message delete can survive; writers must not append to a session
    // that is being deleted.
    private async ValueTask DeleteInStepsAsync(
        Guid sessionId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var ownsSession = await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.Find(session => session.Id == sessionId && session.TenantId == tenantId)
                .AnyAsync(ct),
            cancellationToken);

        // With the session proven to belong to the caller every message of it goes, including legacy rows without a
        // tenant. Without it only the caller's own messages are removed, which repairs an orphan left by a half
        // finished delete without touching another tenant's rows.
        await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => ownsSession
                ? await _messages.DeleteManyAsync(message => message.SessionId == sessionId, ct)
                : await _messages.DeleteManyAsync(
                    message => message.SessionId == sessionId && message.TenantId == tenantId,
                    ct),
            cancellationToken);

        await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.DeleteOneAsync(
                session => session.Id == sessionId && session.TenantId == tenantId,
                ct),
            cancellationToken);

        // The counter is shared by id, so it is removed only when no session with this id exists in any tenant.
        var anySessionLeft = await MongoResiliencePipelines.Transient.ExecuteAsync(
            async ct => await _sessions.Find(session => session.Id == sessionId).AnyAsync(ct),
            cancellationToken);
        if (!anySessionLeft)
        {
            await MongoResiliencePipelines.Transient.ExecuteAsync(
                async ct => await _counters.DeleteOneAsync(counter => counter.Id == sessionId, ct),
                cancellationToken);
        }
    }
}
