using Lari.AI.Core.Home.Domain;

namespace Lari.AI.Runtime.Home;

/// <summary>
/// Process-local counters of the home policy: rates, loops and pending confirmations. With several nodes the limits apply per node,
/// and a confirmation asked on one node is not known on another, so the action is asked again.
/// </summary>
public sealed class HomeActionGuard(TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan RunMemory = TimeSpan.FromHours(1);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string, string), List<DateTimeOffset>> _actions = [];
    private readonly Dictionary<(string, string), DateTimeOffset> _lastByEntity = [];
    private readonly Dictionary<(string, string, string), (string Last, int Count, DateTimeOffset At)> _loops = [];
    private readonly Dictionary<(string, string), Dictionary<string, DateTimeOffset>> _approvals = [];
    private readonly Dictionary<(string, string, string), (string Signature, string RunId, DateTimeOffset AskedAt, DateTimeOffset Expires, string? Question)> _pending = [];

    /// <summary>Counts an action about to run, or says which limit stops it. A stopped action is not counted.</summary>
    public string? TryStartAction(string tenantId, string userKey, string runId, string entityId, string signature, HomeLimits limits)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(limits);
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            Prune(now);
            var loopKey = (tenantId, runId, entityId);
            var (last, count, _) = _loops.TryGetValue(loopKey, out var loop) ? loop : (string.Empty, 0, now);
            // A toggle changes the state back and forth even when it is asked for the same way.
            var changes = signature != last || signature.Contains(",\"toggle", StringComparison.Ordinal);
            var next = changes ? count + 1 : count;
            if (next >= limits.LoopThreshold)
                return $"This run already switched {entityId} back and forth {count} times. Stop and tell the user.";

            if (_lastByEntity.TryGetValue((tenantId, entityId), out var at) && now - at < limits.MinEntityActionInterval)
                return $"Only one action on the same entity every {limits.MinEntityActionInterval.TotalSeconds:0.#} seconds.";

            var actions = _actions.TryGetValue((tenantId, userKey), out var list) ? list : _actions[(tenantId, userKey)] = [];
            actions.RemoveAll(time => now - time >= TimeSpan.FromMinutes(1));
            if (actions.Count >= limits.ActionsPerUserPerMinute)
                return $"Limit of {limits.ActionsPerUserPerMinute} actions per minute reached.";

            actions.Add(now);
            _lastByEntity[(tenantId, entityId)] = now;
            _loops[loopKey] = (signature, next, now);
            return null;
        }
    }

    /// <summary>Counts one approval request, once per <paramref name="requestId"/>; <c>false</c> over the hourly limit.</summary>
    public bool TryRequestApproval(string tenantId, string userKey, string requestId, HomeLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var requests = _approvals.TryGetValue((tenantId, userKey), out var found) ? found : _approvals[(tenantId, userKey)] = [];
            foreach (var old in requests.Where(pair => now - pair.Value >= TimeSpan.FromHours(1)).Select(pair => pair.Key).ToList())
                requests.Remove(old);
            if (requests.ContainsKey(requestId)) return true;
            if (requests.Count >= limits.ApprovalRequestsPerUserPerHour) return false;
            requests[requestId] = now;
            return true;
        }
    }

    /// <summary>
    /// Remembers the action the user is being asked about; it replaces the question of an earlier run. <c>false</c> when the same
    /// run already asked about another action, because one yes cannot say which of two it answers.
    /// </summary>
    public bool AskConfirmation(string tenantId, string userKey, string sessionId, string signature, string runId, TimeSpan lifetime, string? question = null)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var key = (tenantId, userKey, sessionId);
            if (_pending.TryGetValue(key, out var pending) && pending.RunId == runId && pending.Signature != signature) return false;
            _pending[key] = (signature, runId, now, now + lifetime, question);
            return true;
        }
    }

    /// <summary>Whether a question to this person in this session is still waiting for its answer. It uses nothing up.</summary>
    public bool HasPending(string tenantId, string userKey, string sessionId)
    {
        lock (_gate)
        {
            return _pending.TryGetValue((tenantId, userKey, sessionId), out var pending) && _time.GetUtcNow() <= pending.Expires;
        }
    }

    /// <summary>The wording of the question this run asked, while it waits.</summary>
    public string? Question(string tenantId, string userKey, string sessionId, string runId)
    {
        lock (_gate)
        {
            return _pending.TryGetValue((tenantId, userKey, sessionId), out var pending)
                && pending.RunId == runId && _time.GetUtcNow() <= pending.Expires
                ? pending.Question
                : null;
        }
    }

    /// <summary>Drops the pending question, so that a later yes confirms nothing.</summary>
    public void Withdraw(string tenantId, string userKey, string sessionId)
    {
        lock (_gate)
        {
            _pending.Remove((tenantId, userKey, sessionId));
        }
    }

    /// <summary>
    /// Uses up the pending question, when it is for this action, still valid and the answering run was created after it was asked.
    /// </summary>
    public bool TryConfirm(string tenantId, string userKey, string sessionId, string signature, string runId, DateTimeOffset runCreatedAt)
    {
        lock (_gate)
        {
            var key = (tenantId, userKey, sessionId);
            if (!_pending.TryGetValue(key, out var pending) || pending.Signature != signature || pending.RunId == runId
                || runCreatedAt < pending.AskedAt || _time.GetUtcNow() > pending.Expires)
                return false;
            _pending.Remove(key);
            return true;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in _loops.Where(pair => now - pair.Value.At > RunMemory).Select(pair => pair.Key).ToList()) _loops.Remove(key);
        foreach (var key in _pending.Where(pair => now > pair.Value.Expires).Select(pair => pair.Key).ToList()) _pending.Remove(key);
    }
}
