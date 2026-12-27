using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;

namespace Lari.AI.Core.Conversations.Ports;

/// <summary>Stores chat sessions.</summary>
public interface IChatSessionStore
{
    /// <summary>Returns the session when it belongs to <paramref name="tenantId"/>; another tenant's session reads as absent.</summary>
    ValueTask<ChatSession?> GetAsync(Guid sessionId, string tenantId, CancellationToken cancellationToken = default);
    /// <summary>
    /// Lists the sessions of the tenant, optionally of one user and within a time range, a page of <paramref name="limit"/> starting at <paramref name="offset"/>.
    /// </summary>
    ValueTask<IReadOnlyList<ChatSession>> ListAsync(
        string tenantId,
        string? userId = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default);

    /// <summary>The most sessions the default <see cref="ListPageAsync"/> reads from <see cref="ListAsync"/>.</summary>
    public const int FallbackReadLimit = 50_000;

    /// <summary>
    /// Returns up to <paramref name="pageSize"/> sessions of the tenant strictly after <paramref name="after"/> in the total
    /// order <c>(CreatedAt descending, Id descending)</c>, inside the inclusive <paramref name="since"/> and
    /// <paramref name="until"/> window. First-party stores override this with an indexed keyset query. The default
    /// implementation lets a host store that only implements <see cref="ListAsync"/> keep working: it reads at most
    /// <see cref="FallbackReadLimit"/> sessions (the newest ones) and pages over them in memory, so it is neither
    /// tie-safe against concurrent writes nor able to see sessions beyond that cap.
    /// </summary>
    async ValueTask<IReadOnlyList<ChatSession>> ListPageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? until,
        Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var rows = await ListAsync(tenantId, null, since, until, FallbackReadLimit, 0, cancellationToken);
        return rows
            .Where(row => after is null
                || row.CreatedAt < after.Timestamp
                || (row.CreatedAt == after.Timestamp && row.Id.CompareTo(after.Id) < 0))
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Take(pageSize)
            .ToArray();
    }

    /// <summary>
    /// Returns up to <paramref name="pageSize"/> sessions of <paramref name="userId"/> in the tenant strictly after <paramref name="after"/>
    /// in the order <c>(CreatedAt descending, Id descending)</c>: the keyset page of one user's own list. The default reads at most
    /// <see cref="FallbackReadLimit"/> of the user's newest sessions through <see cref="ListAsync"/> and pages over them in memory; the
    /// first-party stores override it with an indexed query.
    /// </summary>
    async ValueTask<IReadOnlyList<ChatSession>> ListUserPageAsync(
        string tenantId,
        string userId,
        Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var rows = await ListAsync(tenantId, userId, null, null, FallbackReadLimit, 0, cancellationToken);
        return rows
            .Where(row => after is null
                || row.CreatedAt < after.Timestamp
                || (row.CreatedAt == after.Timestamp && row.Id.CompareTo(after.Id) < 0))
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Take(pageSize)
            .ToArray();
    }

    /// <summary>
    /// Returns one section of a user's conversation list: the sessions that are pinned or not and archived or not, strictly after
    /// <paramref name="after"/> in the order <c>(CreatedAt descending, Id descending)</c>. The default filters at most
    /// <see cref="FallbackReadLimit"/> of the user's newest sessions in memory; the first-party stores override it with a query.
    /// </summary>
    async ValueTask<IReadOnlyList<ChatSession>> ListUserSectionPageAsync(
        string tenantId,
        string userId,
        bool pinned,
        bool archived,
        Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var rows = await ListAsync(tenantId, userId, null, null, FallbackReadLimit, 0, cancellationToken);
        return rows
            .Where(row => (row.PinnedAt is not null) == pinned && (row.ArchivedAt is not null) == archived)
            .Where(row => after is null
                || row.CreatedAt < after.Timestamp
                || (row.CreatedAt == after.Timestamp && row.Id.CompareTo(after.Id) < 0))
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Take(pageSize)
            .ToArray();
    }

    /// <summary>
    /// Pins, unpins, archives or restores the session (see <see cref="ChatSession.WithListState"/>) and returns the updated session,
    /// or <see langword="null"/> when it does not exist for <paramref name="tenantId"/>. First-party stores change only those two
    /// fields atomically. The default reads and upserts the whole session.
    /// </summary>
    async ValueTask<ChatSession?> SetListStateAsync(
        Guid sessionId,
        string tenantId,
        bool? pinned,
        bool? archived,
        CancellationToken cancellationToken = default)
    {
        var session = await GetAsync(sessionId, tenantId, cancellationToken);
        if (session is null)
        {
            return null;
        }

        var changed = session.WithListState(pinned, archived, DateTimeOffset.UtcNow);
        await UpsertAsync(changed, cancellationToken);
        return changed;
    }

    /// <summary>
    /// Rates the answer of <paramref name="runId"/> in the session, or removes its rating for <c>null</c>; <c>false</c> when the
    /// session does not exist for <paramref name="tenantId"/>. First-party stores change only that entry, atomically. The default
    /// reads and upserts the whole session.
    /// </summary>
    async ValueTask<bool> SetAnswerFeedbackAsync(
        Guid sessionId,
        string tenantId,
        Guid runId,
        string? rating,
        CancellationToken cancellationToken = default)
    {
        var session = await GetAsync(sessionId, tenantId, cancellationToken);
        if (session is null)
        {
            return false;
        }

        await UpsertAsync(session.WithAnswerFeedback(runId, rating), cancellationToken);
        return true;
    }

    /// <summary>
    /// The sessions the tenant created inside the window as rollup rows (<see cref="Billing.Domain.UsageRollupKind.SessionsStarted"/>), one per UTC
    /// creation day, user and default agent, counted by the store itself; <paramref name="since"/> is inclusive and
    /// <paramref name="untilExclusive"/> exclusive. A session without a user or a default agent has the empty string for it. The default
    /// is the <see cref="Billing.Domain.UsageRollupFold"/> over <see cref="ListPageAsync"/>.
    /// </summary>
    async ValueTask<IReadOnlyList<Billing.Domain.UsageRollupRow>> CountCreatedAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        CancellationToken cancellationToken = default)
    {
        var accumulator = new Billing.Domain.UsageRollupFold.Accumulator();
        Billing.Domain.UsagePageCursor? cursor = null;
        var until = untilExclusive.AddTicks(-1);
        const int pageSize = 1000;
        for (;;)
        {
            var page = await ListPageAsync(tenantId, since, until, cursor, pageSize, cancellationToken);
            foreach (var session in page)
            {
                if (session.CreatedAt >= untilExclusive) continue;
                accumulator.Add(session);
            }

            if (page.Count < pageSize) break;
            cursor = new Billing.Domain.UsagePageCursor(page[^1].CreatedAt, page[^1].Id);
        }

        return accumulator.ToRows();
    }

    /// <summary>Creates or replaces the session.</summary>
    ValueTask UpsertAsync(ChatSession session, CancellationToken cancellationToken = default);
    /// <summary>Deletes the session and returns when it is gone.</summary>
    ValueTask DeleteAsync(Guid sessionId, string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the title of the session and returns the updated session, or <see langword="null"/> when the session does not exist for
    /// <paramref name="tenantId"/>. First-party stores change only the title, atomically, so a rename cannot overwrite the usage totals a
    /// running turn is incrementing. The default reads and upserts the whole session, which is enough for a host store that has no
    /// concurrent usage writer.
    /// </summary>
    async ValueTask<ChatSession?> RenameAsync(Guid sessionId, string tenantId, string? title, CancellationToken cancellationToken = default)
    {
        var session = await GetAsync(sessionId, tenantId, cancellationToken);
        if (session is null)
        {
            return null;
        }

        var renamed = session with { Title = title };
        await UpsertAsync(renamed, cancellationToken);
        return renamed;
    }

    /// <summary>
    /// Atomically applies a usage/cost delta to the session's aggregate totals
    /// and its per-model breakdown (keyed <c>provider|modelId</c>), returning the
    /// post-increment session, or <see langword="null"/> if the session does not
    /// exist. Implementations must perform this as a single atomic operation
    /// (e.g. a Mongo <c>$inc</c> via <c>FindOneAndUpdate</c>, or row-level locking
    /// in a relational store) rather than a read-modify-write full-document
    /// replace, so concurrent commits to the same session (parallel runs/tool
    /// calls, including across separate app instances) cannot lose an update.
    ///
    /// Callers that need to undo an increment (e.g. a budget check that rejects
    /// the usage after the fact) can call this again with negated deltas.
    ///
    /// Increments are atomic in the stores.
    /// </summary>
    ValueTask<ChatSession?> IncrementUsageAsync(
        Guid sessionId,
        string tenantId,
        string provider,
        string modelId,
        TokenUsage usageDelta,
        decimal costDelta,
        string? currency,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that <paramref name="activation"/>'s skill is active for the rest of the conversation: appended at the end of
    /// <see cref="ChatSession.ActiveSkills"/> unless the same agent already has the key (then <see cref="SkillActivationOutcome.AlreadyActive"/>),
    /// and refused with <see cref="SkillActivationOutcome.LimitReached"/> when the session already holds <paramref name="maxActive"/>
    /// entries. The check and the write are one atomic step in the first-party stores. The default reads and upserts the whole session,
    /// which is enough for a host store without a concurrent writer; two simultaneous first activations can lose one there.
    /// </summary>
    async ValueTask<SkillActivationOutcome> ActivateSkillAsync(
        Guid sessionId,
        string tenantId,
        SessionSkillActivation activation,
        int maxActive,
        CancellationToken cancellationToken = default)
    {
        var session = await GetAsync(sessionId, tenantId, cancellationToken);
        if (session is null)
        {
            return SkillActivationOutcome.SessionNotFound;
        }

        if (session.ActiveSkills.Any(entry => SessionSkillMatch.Same(entry, activation.AgentId, activation.SkillKey)))
        {
            return SkillActivationOutcome.AlreadyActive;
        }

        if (session.ActiveSkills.Count >= maxActive)
        {
            return SkillActivationOutcome.LimitReached;
        }

        await UpsertAsync(session with { ActiveSkills = [.. session.ActiveSkills, activation] }, cancellationToken);
        return SkillActivationOutcome.Activated;
    }

    /// <summary>
    /// Removes the entries of <paramref name="agentId"/> whose key is in <paramref name="skillKeys"/> (case-insensitive) from the
    /// session's active skills, keeping the order of the others. A missing session or key is ignored. Atomic in the first-party
    /// stores; the default reads and upserts the whole session.
    /// </summary>
    async ValueTask RemoveActiveSkillsAsync(
        Guid sessionId,
        string tenantId,
        AgentId agentId,
        IReadOnlyCollection<string> skillKeys,
        CancellationToken cancellationToken = default)
    {
        var session = await GetAsync(sessionId, tenantId, cancellationToken);
        if (session is null || skillKeys.Count == 0)
        {
            return;
        }

        var kept = session.ActiveSkills
            .Where(entry => !skillKeys.Any(key => SessionSkillMatch.Same(entry, agentId, key)))
            .ToList();
        if (kept.Count != session.ActiveSkills.Count)
        {
            await UpsertAsync(session with { ActiveSkills = kept }, cancellationToken);
        }
    }

    /// <summary>
    /// Atomically counts calls to a model that had no price in the session's per-model breakdown
    /// (<see cref="ModelUsage.UnpricedCalls"/>), so a session cost can be shown as a lower bound. The default
    /// does nothing, so stores that do not track it stay valid.
    /// </summary>
    ValueTask IncrementUnpricedCallsAsync(
        Guid sessionId,
        string tenantId,
        string provider,
        string modelId,
        int calls = 1,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}

/// <summary>Stores the messages of chat sessions.</summary>
public interface IChatMessageStore
{
    /// <summary>
    /// Returns the newest <paramref name="limit"/> messages of the session, oldest first, and only those stored for
    /// <paramref name="tenantId"/>. A message without a tenant is never returned.
    /// </summary>
    ValueTask<IReadOnlyList<ChatMessageRecord>> GetHistoryAsync(Guid sessionId, string tenantId, int limit = 50, CancellationToken cancellationToken = default);
    /// <summary>Appends the message to its session.</summary>
    ValueTask AddAsync(ChatMessageRecord message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the listed messages of the session that are stored for <paramref name="tenantId"/> and returns how many were removed; ids of
    /// other sessions or tenants are left alone. First-party stores implement it; the default throws <see cref="NotSupportedException"/>,
    /// so a host store that cannot delete never reports messages as discarded.
    /// </summary>
    ValueTask<int> DeleteMessagesAsync(
        Guid sessionId, string tenantId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This message store cannot delete messages.");

    /// <summary>
    /// Appends the message unless the session already holds a message with the same <see cref="ChatMessageRecord.Id"/>, and returns the stored
    /// record (with its <see cref="ChatMessageRecord.Sequence"/>) and whether it was created now. First-party stores make the check and the
    /// write one step (the id is a unique key), so two replicas adding the same id store it once. The default reads the newest
    /// <see cref="DefaultLookupWindow"/> messages and then adds, which is enough for a host store with a single writer; two simultaneous
    /// first adds can both store the message there.
    /// </summary>
    async ValueTask<ChatMessageAddResult> AddIfAbsentAsync(ChatMessageRecord message, CancellationToken cancellationToken = default)
    {
        var tenantId = message.TenantId ?? string.Empty;
        var existing = (await GetHistoryAsync(message.SessionId, tenantId, DefaultLookupWindow, cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == message.Id);
        if (existing is not null)
        {
            return new ChatMessageAddResult(existing, false);
        }

        await AddAsync(message, cancellationToken);
        var stored = (await GetHistoryAsync(message.SessionId, tenantId, DefaultLookupWindow, cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == message.Id);
        return new ChatMessageAddResult(stored ?? message, true);
    }

    /// <summary>
    /// Returns the newest <paramref name="limit"/> messages of the session whose <see cref="ChatMessageRecord.Sequence"/> is less than
    /// <paramref name="beforeSequence"/>, oldest first, and only those stored for <paramref name="tenantId"/>: the page before the one a client
    /// already holds. The default reads the newest <see cref="DefaultReadWindow"/> messages and filters.
    /// </summary>
    async ValueTask<IReadOnlyList<ChatMessageRecord>> GetBeforeAsync(
        Guid sessionId,
        string tenantId,
        long beforeSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Array.Empty<ChatMessageRecord>();
        }

        return (await GetHistoryAsync(sessionId, tenantId, DefaultReadWindow, cancellationToken))
            .Where(message => message.Sequence < beforeSequence)
            .OrderByDescending(message => message.Sequence)
            .Take(limit)
            .OrderBy(message => message.Sequence)
            .ToArray();
    }

    /// <summary>
    /// Returns the messages of the session whose <see cref="ChatMessageRecord.Sequence"/> is greater than <paramref name="afterSequence"/>,
    /// oldest first, at most <paramref name="limit"/>, and only those stored for <paramref name="tenantId"/>. The sequence is an order, not a
    /// count: it can skip values. The default reads the newest <see cref="DefaultReadWindow"/> messages and filters.
    /// </summary>
    async ValueTask<IReadOnlyList<ChatMessageRecord>> GetAfterAsync(
        Guid sessionId,
        string tenantId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Array.Empty<ChatMessageRecord>();
        }

        return (await GetHistoryAsync(sessionId, tenantId, DefaultReadWindow, cancellationToken))
            .Where(message => message.Sequence > afterSequence)
            .OrderBy(message => message.Sequence)
            .Take(limit)
            .ToArray();
    }

    /// <summary>
    /// Returns the messages of the session stored after the message <paramref name="afterMessageId"/>, oldest first, at most
    /// <paramref name="limit"/>, and only those stored for <paramref name="tenantId"/>; <see langword="null"/> when that message is not in the
    /// session (it was deleted, or belongs to another tenant), so the caller can read the history another way. An empty list means it is the
    /// last message. First-party stores resolve the message and read from its position in the store; the default looks the message up in the
    /// newest <see cref="DefaultReadWindow"/> messages and then uses <see cref="GetAfterAsync"/>.
    /// </summary>
    async ValueTask<IReadOnlyList<ChatMessageRecord>?> GetAfterMessageAsync(
        Guid sessionId,
        string tenantId,
        Guid afterMessageId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var anchor = (await GetHistoryAsync(sessionId, tenantId, DefaultReadWindow, cancellationToken))
            .FirstOrDefault(message => message.Id == afterMessageId);
        return anchor is null ? null : await GetAfterAsync(sessionId, tenantId, anchor.Sequence, limit, cancellationToken);
    }

    /// <summary>How many of the newest messages the default <see cref="AddIfAbsentAsync"/> looks through.</summary>
    public const int DefaultLookupWindow = 1_000;

    /// <summary>How many of the newest messages the default <see cref="GetAfterAsync"/> reads.</summary>
    public const int DefaultReadWindow = 5_000;
}

/// <summary>The result of <see cref="IChatMessageStore.AddIfAbsentAsync"/>.</summary>
/// <param name="Message">The stored message, with its sequence.</param>
/// <param name="Created">True when this call stored it; false when it was already there.</param>
public sealed record ChatMessageAddResult(ChatMessageRecord Message, bool Created);

