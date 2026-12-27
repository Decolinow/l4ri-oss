using System.Collections.Concurrent;
using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// The agent drafts under test, kept in this process for <see cref="Lifetime"/> and never listed or saved. A run whose draft is
/// gone (expired, a restart, another replica) fails instead of using the saved agent.
/// </summary>
public sealed class AgentDraftStore(TimeProvider? time = null)
{
    /// <summary>How long a draft stays runnable, approvals included.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>The most drafts one person keeps; testing again beyond it drops that person's oldest.</summary>
    public const int MaxDraftsPerUser = 20;

    private const int MaxDrafts = 500;
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Keeps <paramref name="draft"/> for the person who tests it.</summary>
    public void Add(string tenantId, string userId, AgentDefinition draft)
    {
        var now = _time.GetUtcNow();
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now) _entries.TryRemove(key, out _);
        }

        // One person's tests only push out their own; when the store is full, the tenant that holds the most gives way.
        var own = _entries.Where(pair => pair.Value.UserId == userId
            && string.Equals(pair.Value.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var (key, _) in own.OrderBy(pair => pair.Value.ExpiresAt).Take(own.Count - MaxDraftsPerUser + 1))
        {
            _entries.TryRemove(key, out _);
        }

        while (_entries.Count >= MaxDrafts)
        {
            var largest = _entries.GroupBy(pair => pair.Value.TenantId, StringComparer.OrdinalIgnoreCase).MaxBy(group => group.Count())!;
            _entries.TryRemove(largest.MinBy(pair => pair.Value.ExpiresAt).Key, out _);
        }

        _entries[draft.VersionId.Value] = new Entry(tenantId, userId, draft, now + Lifetime);
    }

    /// <summary>The draft of the tenant with this version id, or null.</summary>
    public AgentDefinition? Get(string tenantId, AgentVersionId versionId)
        => Find(tenantId, versionId)?.Draft;

    /// <summary>Whether <paramref name="userId"/> is who created the draft.</summary>
    public bool IsOwner(string tenantId, AgentVersionId versionId, string userId)
        => string.Equals(Find(tenantId, versionId)?.UserId, userId, StringComparison.Ordinal);

    private Entry? Find(string tenantId, AgentVersionId versionId)
        => _entries.TryGetValue(versionId.Value, out var entry)
            && entry.ExpiresAt > _time.GetUtcNow()
            && string.Equals(entry.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                ? entry
                : null;

    private sealed record Entry(string TenantId, string UserId, AgentDefinition Draft, DateTimeOffset ExpiresAt);
}
