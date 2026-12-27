using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;

namespace Lari.AI.Runtime.Conversations.Infrastructure.InMemory;

/// <summary>
/// Retention settings for <see cref="InMemoryChatStore"/>.
/// </summary>
public sealed class InMemoryChatStoreOptions
{
    /// <summary>Default for <see cref="MaxSessions"/>.</summary>
    public const int DefaultMaxSessions = 10_000;

    /// <summary>Default for <see cref="MaxMessagesPerSession"/>.</summary>
    public const int DefaultMaxMessagesPerSession = 1_000;

    /// <summary>
    /// Maximum number of chat sessions kept. When a new session would exceed the cap, the session with the
    /// oldest <c>CreatedAt</c> is evicted together with its messages. Must be at least 1.
    /// </summary>
    public int MaxSessions { get; init; } = DefaultMaxSessions;

    /// <summary>
    /// Maximum number of messages kept per session. When exceeded, the oldest messages of that session are
    /// dropped and the newest are kept. Must be at least 1.
    /// </summary>
    public int MaxMessagesPerSession { get; init; } = DefaultMaxMessagesPerSession;
}

/// <summary>
/// Process-local chat session and message store for single-node and development hosting. Growth is bounded by
/// <see cref="InMemoryChatStoreOptions"/>: the oldest sessions are evicted above <see cref="InMemoryChatStoreOptions.MaxSessions"/>
/// and each session keeps only its newest <see cref="InMemoryChatStoreOptions.MaxMessagesPerSession"/> messages.
/// </summary>
public sealed class InMemoryChatStore : IChatSessionStore, IChatMessageStore
{
    private readonly Dictionary<Guid, ChatSession> _sessions = new();
    private readonly Dictionary<Guid, List<ChatMessageRecord>> _messages = new();
    private readonly Dictionary<Guid, long> _nextSequence = new();
    private readonly object _lock = new();
    private readonly int _maxSessions;
    private readonly int _maxMessagesPerSession;

    /// <summary>Creates the store with the options.</summary>
    public InMemoryChatStore(InMemoryChatStoreOptions? options = null)
    {
        var effective = options ?? new InMemoryChatStoreOptions();
        if (effective.MaxSessions < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), effective.MaxSessions, "MaxSessions must be at least 1.");
        }

        if (effective.MaxMessagesPerSession < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                effective.MaxMessagesPerSession,
                "MaxMessagesPerSession must be at least 1.");
        }

        _maxSessions = effective.MaxSessions;
        _maxMessagesPerSession = effective.MaxMessagesPerSession;
    }

    /// <summary>Test-only visibility into the number of retained sessions.</summary>
    internal int SessionCountForTests
    {
        get
        {
            lock (_lock)
            {
                return _sessions.Count;
            }
        }
    }

    /// <summary>Test-only visibility into the number of retained messages for a session.</summary>
    internal int MessageCountForTests(Guid sessionId)
    {
        lock (_lock)
        {
            return _messages.TryGetValue(sessionId, out var history) ? history.Count : 0;
        }
    }

    /// <inheritdoc />
    public ValueTask<ChatSession?> GetAsync(Guid sessionId, string tenantId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var session = _sessions.GetValueOrDefault(sessionId);
            return ValueTask.FromResult(session is not null && session.TenantId == tenantId ? session : null);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChatSession>> ListAsync(
        string tenantId,
        string? userId = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var query = _sessions.Values
                .Where(s => s.TenantId == tenantId);

            if (userId != null) query = query.Where(s => s.UserId == userId);
            if (since.HasValue) query = query.Where(s => s.CreatedAt >= since.Value);
            if (until.HasValue) query = query.Where(s => s.CreatedAt <= until.Value);

            var list = query
                .OrderByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.Id)
                .Skip(offset)
                .Take(limit)
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<ChatSession>>(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChatSession>> ListPageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? until,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        lock (_lock)
        {
            var list = _sessions.Values
                .Where(s => s.TenantId == tenantId
                    && (!since.HasValue || s.CreatedAt >= since.Value)
                    && (!until.HasValue || s.CreatedAt <= until.Value)
                    && (after is null
                        || s.CreatedAt < after.Timestamp
                        || (s.CreatedAt == after.Timestamp && s.Id.CompareTo(after.Id) < 0)))
                .OrderByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.Id)
                .Take(pageSize)
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<ChatSession>>(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChatSession>> ListUserPageAsync(
        string tenantId,
        string userId,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        lock (_lock)
        {
            var list = _sessions.Values
                .Where(s => s.TenantId == tenantId
                    && s.UserId == userId
                    && (after is null
                        || s.CreatedAt < after.Timestamp
                        || (s.CreatedAt == after.Timestamp && s.Id.CompareTo(after.Id) < 0)))
                .OrderByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.Id)
                .Take(pageSize)
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<ChatSession>>(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChatSession>> ListUserSectionPageAsync(
        string tenantId,
        string userId,
        bool pinned,
        bool archived,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        lock (_lock)
        {
            var list = _sessions.Values
                .Where(s => s.TenantId == tenantId
                    && s.UserId == userId
                    && (s.PinnedAt is not null) == pinned
                    && (s.ArchivedAt is not null) == archived
                    && (after is null
                        || s.CreatedAt < after.Timestamp
                        || (s.CreatedAt == after.Timestamp && s.Id.CompareTo(after.Id) < 0)))
                .OrderByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.Id)
                .Take(pageSize)
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<ChatSession>>(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<ChatSession?> SetListStateAsync(
        Guid sessionId,
        string tenantId,
        bool? pinned,
        bool? archived,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionId, out var session) || session.TenantId != tenantId)
            {
                return ValueTask.FromResult<ChatSession?>(null);
            }

            var changed = session.WithListState(pinned, archived, DateTimeOffset.UtcNow);
            _sessions[sessionId] = changed;
            return ValueTask.FromResult<ChatSession?>(changed);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> SetAnswerFeedbackAsync(
        Guid sessionId,
        string tenantId,
        Guid runId,
        string? rating,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionId, out var session) || session.TenantId != tenantId)
            {
                return ValueTask.FromResult(false);
            }

            _sessions[sessionId] = session.WithAnswerFeedback(runId, rating);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<Lari.AI.Core.Billing.Domain.UsageRollupRow>> CountCreatedAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult(Lari.AI.Core.Billing.Domain.UsageRollupFold.FromSessions(
                _sessions.Values.Where(s => s.TenantId == tenantId && s.CreatedAt >= since && s.CreatedAt < untilExclusive).ToList()));
        }
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(ChatSession session, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(session.Id, out var existing)
                && !existing.TenantId.Equals(session.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException(
                    "The session belongs to another tenant and cannot be overwritten.");
            }

            var isNew = !_sessions.ContainsKey(session.Id);
            _sessions[session.Id] = session;
            if (isNew)
            {
                EvictOldestSessionsAboveCap(session.Id);
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask DeleteAsync(Guid sessionId, string tenantId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(sessionId, out var owned) && owned.TenantId == tenantId)
            {
                _sessions.Remove(sessionId);
                _messages.Remove(sessionId);
                _nextSequence.Remove(sessionId);
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask<ChatSession?> RenameAsync(
        Guid sessionId,
        string tenantId,
        string? title,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionId, out var session) || session.TenantId != tenantId)
            {
                return ValueTask.FromResult<ChatSession?>(null);
            }

            var renamed = session with { Title = title };
            _sessions[sessionId] = renamed;
            return ValueTask.FromResult<ChatSession?>(renamed);
        }
    }

    /// <inheritdoc />
    public ValueTask<ChatSession?> IncrementUsageAsync(
        Guid sessionId,
        string tenantId,
        string provider,
        string modelId,
        TokenUsage usageDelta,
        decimal costDelta,
        string? currency,
        CancellationToken cancellationToken = default)
    {
        // The exclusive lock already makes this atomic with respect to every
        // other operation on this in-memory store (single process only — see
        // IChatSessionStore.IncrementUsageAsync for the cross-instance contract
        // Mongo's $inc-based implementation upholds instead).
        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionId, out var session) || session.TenantId != tenantId)
            {
                return ValueTask.FromResult<ChatSession?>(null);
            }

            var modelKey = $"{provider}|{modelId}";
            var modelUsage = new ModelUsage(provider, modelId, usageDelta, costDelta);
            var modelBreakdown = new Dictionary<string, ModelUsage>(session.ModelUsage);
            modelBreakdown[modelKey] = modelBreakdown.TryGetValue(modelKey, out var existing)
                ? existing + modelUsage
                : modelUsage;

            var updated = session with
            {
                TotalUsage = session.TotalUsage + usageDelta,
                TotalCost = session.TotalCost + costDelta,
                Currency = currency ?? session.Currency,
                ModelUsage = modelBreakdown
            };

            _sessions[sessionId] = updated;
            return ValueTask.FromResult<ChatSession?>(updated);
        }
    }

    /// <inheritdoc />
    public ValueTask IncrementUnpricedCallsAsync(
        Guid sessionId,
        string tenantId,
        string provider,
        string modelId,
        int calls = 1,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionId, out var session) || session.TenantId != tenantId)
            {
                return ValueTask.CompletedTask;
            }

            var modelKey = $"{provider}|{modelId}";
            var modelBreakdown = new Dictionary<string, ModelUsage>(session.ModelUsage);
            modelBreakdown[modelKey] = modelBreakdown.TryGetValue(modelKey, out var existing)
                ? existing with { UnpricedCalls = existing.UnpricedCalls + calls }
                : new ModelUsage(provider, modelId, new TokenUsage(0, 0, 0, 0), 0m, calls);
            _sessions[sessionId] = session with { ModelUsage = modelBreakdown };
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask<SkillActivationOutcome> ActivateSkillAsync(
        Guid sessionId,
        string tenantId,
        SessionSkillActivation activation,
        int maxActive,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionId, out var session) || session.TenantId != tenantId)
            {
                return ValueTask.FromResult(SkillActivationOutcome.SessionNotFound);
            }

            if (session.ActiveSkills.Any(entry => SessionSkillMatch.Same(entry, activation.AgentId, activation.SkillKey)))
            {
                return ValueTask.FromResult(SkillActivationOutcome.AlreadyActive);
            }

            if (session.ActiveSkills.Count >= maxActive)
            {
                return ValueTask.FromResult(SkillActivationOutcome.LimitReached);
            }

            _sessions[sessionId] = session with { ActiveSkills = [.. session.ActiveSkills, activation] };
            return ValueTask.FromResult(SkillActivationOutcome.Activated);
        }
    }

    /// <inheritdoc />
    public ValueTask RemoveActiveSkillsAsync(
        Guid sessionId,
        string tenantId,
        AgentId agentId,
        IReadOnlyCollection<string> skillKeys,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(sessionId, out var session) && session.TenantId == tenantId)
            {
                var kept = session.ActiveSkills
                    .Where(entry => !skillKeys.Any(key => SessionSkillMatch.Same(entry, agentId, key)))
                    .ToList();
                if (kept.Count != session.ActiveSkills.Count)
                {
                    _sessions[sessionId] = session with { ActiveSkills = kept };
                }
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChatMessageRecord>> GetHistoryAsync(Guid sessionId, string tenantId, int limit = 50, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_messages.TryGetValue(sessionId, out var history))
            {
                return ValueTask.FromResult<IReadOnlyList<ChatMessageRecord>>(Array.Empty<ChatMessageRecord>());
            }

            var list = history
                .Where(m => m.TenantId == tenantId)
                .OrderBy(m => m.CreatedAt)
                .ThenBy(m => m.Sequence)
                .TakeLast(Math.Max(limit, 0))
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<ChatMessageRecord>>(list);
        }
    }

    /// <inheritdoc />
    public ValueTask AddAsync(ChatMessageRecord message, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_messages.TryGetValue(message.SessionId, out var history))
            {
                history = new List<ChatMessageRecord>();
                _messages[message.SessionId] = history;
            }

            var next = _nextSequence.GetValueOrDefault(message.SessionId) + 1;
            _nextSequence[message.SessionId] = next;
            history.Add(message with { Sequence = next });
            var excess = history.Count - _maxMessagesPerSession;
            if (excess > 0)
            {
                history.RemoveRange(0, excess);
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteMessagesAsync(
        Guid sessionId, string tenantId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken = default)
    {
        var ids = messageIds.ToHashSet();
        lock (_lock)
        {
            return ValueTask.FromResult(_messages.TryGetValue(sessionId, out var history)
                ? history.RemoveAll(m => m.TenantId == tenantId && ids.Contains(m.Id))
                : 0);
        }
    }

    /// <inheritdoc />
    public ValueTask<ChatMessageAddResult> AddIfAbsentAsync(ChatMessageRecord message, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_messages.TryGetValue(message.SessionId, out var existingHistory))
            {
                var existing = existingHistory.FirstOrDefault(candidate => candidate.Id == message.Id);
                if (existing is not null)
                {
                    return ValueTask.FromResult(new ChatMessageAddResult(existing, false));
                }
            }

            if (!_messages.TryGetValue(message.SessionId, out var history))
            {
                history = new List<ChatMessageRecord>();
                _messages[message.SessionId] = history;
            }

            var next = _nextSequence.GetValueOrDefault(message.SessionId) + 1;
            _nextSequence[message.SessionId] = next;
            var stored = message with { Sequence = next };
            history.Add(stored);
            var excess = history.Count - _maxMessagesPerSession;
            if (excess > 0)
            {
                history.RemoveRange(0, excess);
            }

            return ValueTask.FromResult(new ChatMessageAddResult(stored, true));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChatMessageRecord>?> GetAfterMessageAsync(
        Guid sessionId,
        string tenantId,
        Guid afterMessageId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_messages.TryGetValue(sessionId, out var history))
            {
                return ValueTask.FromResult<IReadOnlyList<ChatMessageRecord>?>(null);
            }

            var anchor = history.FirstOrDefault(m => m.Id == afterMessageId && m.TenantId == tenantId);
            if (anchor is null)
            {
                return ValueTask.FromResult<IReadOnlyList<ChatMessageRecord>?>(null);
            }

            IReadOnlyList<ChatMessageRecord> later = limit <= 0
                ? Array.Empty<ChatMessageRecord>()
                : history.Where(m => m.TenantId == tenantId && m.Sequence > anchor.Sequence).OrderBy(m => m.Sequence).Take(limit).ToList();
            return ValueTask.FromResult<IReadOnlyList<ChatMessageRecord>?>(later);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChatMessageRecord>> GetAfterAsync(
        Guid sessionId,
        string tenantId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (limit <= 0 || !_messages.TryGetValue(sessionId, out var history))
            {
                return ValueTask.FromResult<IReadOnlyList<ChatMessageRecord>>(Array.Empty<ChatMessageRecord>());
            }

            var list = history
                .Where(m => m.TenantId == tenantId && m.Sequence > afterSequence)
                .OrderBy(m => m.Sequence)
                .Take(limit)
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<ChatMessageRecord>>(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ChatMessageRecord>> GetBeforeAsync(
        Guid sessionId,
        string tenantId,
        long beforeSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (limit <= 0 || !_messages.TryGetValue(sessionId, out var history))
            {
                return ValueTask.FromResult<IReadOnlyList<ChatMessageRecord>>(Array.Empty<ChatMessageRecord>());
            }

            var list = history
                .Where(m => m.TenantId == tenantId && m.Sequence < beforeSequence)
                .OrderByDescending(m => m.Sequence)
                .Take(limit)
                .OrderBy(m => m.Sequence)
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<ChatMessageRecord>>(list);
        }
    }

    /// <summary>
    /// Evicts the oldest sessions other than <paramref name="justInserted"/> until the cap holds, so a
    /// write that just succeeded is never dropped by its own eviction. Must be called while holding <see cref="_lock"/>.
    /// </summary>
    private void EvictOldestSessionsAboveCap(Guid justInserted)
    {
        while (_sessions.Count > _maxSessions)
        {
            var oldest = _sessions.Values
                .Where(session => session.Id != justInserted)
                .OrderBy(session => session.CreatedAt)
                .First();
            _sessions.Remove(oldest.Id);
            _messages.Remove(oldest.Id);
            _nextSequence.Remove(oldest.Id);
        }
    }
}
