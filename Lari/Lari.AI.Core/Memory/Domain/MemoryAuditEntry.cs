using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>What an audit entry records.</summary>
public enum MemoryAuditAction
{
    /// <summary>A memory was saved.</summary>
    Write,

    /// <summary>A search ran; the entry holds an excerpt of the query.</summary>
    Search,

    /// <summary>A memory was deleted.</summary>
    Delete,

    /// <summary>The content of a memory was changed.</summary>
    Update
}

/// <summary>
/// One entry of the memory audit trail: a write, a search or a delete. The trail is also the index the service uses to list and erase
/// the memories of a user, so a write entry outlives its memory only as a marker (<see cref="DeletedDetail"/>).
/// </summary>
/// <param name="Id">Unique id of the entry.</param>
/// <param name="TenantId">The tenant.</param>
/// <param name="UserId">The user whose memory or search it is.</param>
/// <param name="Action">What happened.</param>
/// <param name="Detail">The content of the memory (at most <see cref="MaxDetailCharacters"/> characters, which is the longest a memory can be, so it is never cut), or for a search entry only the hash and length of the query (<see cref="DescribeSearchQuery"/>); replaced by <see cref="DeletedDetail"/> or <see cref="RedactedSearchDetail"/> when erased.</param>
/// <param name="Timestamp">When it happened (UTC).</param>
public sealed record MemoryAuditEntry(
    Guid Id,
    string TenantId,
    string UserId,
    MemoryAuditAction Action,
    string Detail,
    DateTimeOffset Timestamp)
{
    /// <summary>The most characters of a memory kept in <see cref="Detail"/>: the longest content a memory may have.</summary>
    public const int MaxDetailCharacters = 4_000;

    /// <summary>The <see cref="Detail"/> a write entry carries after its memory was deleted.</summary>
    public const string DeletedDetail = "[deleted]";

    /// <summary>
    /// What a search entry keeps of the query: the first 16 hex digits of its SHA-256 hash and its length in characters
    /// (<c>sha256:3f2a...;length:42</c>), never the text. The same query always gives the same detail, so repeated searches can be counted.
    /// </summary>
    public static string DescribeSearchQuery(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(query));
        return $"sha256:{Convert.ToHexString(hash, 0, 8).ToLowerInvariant()};length:{query.Length}";
    }

    /// <summary>The <see cref="Detail"/> a search entry carries after its query excerpt was erased or aged out.</summary>
    public const string RedactedSearchDetail = "[redacted]";

    /// <summary>The memory the entry is about; null for a search entry.</summary>
    public string? MemoryId { get; init; }

    /// <summary>The session the operation ran in.</summary>
    public string? SessionId { get; init; }

    /// <summary>The run that saved the memory (write entries only).</summary>
    public string? RunId { get; init; }

    /// <summary>
    /// The agent that wrote the memory (write entries only). The retention sweep judges a memory by this agent's policy; an
    /// entry without it, including every entry written before the field existed, follows the tenant policy.
    /// </summary>
    public AgentId? AgentId { get; init; }

    /// <summary>The agent the memory is private to (write and update entries); null when it is shared. See <see cref="UserMemory.AgentScope"/>.</summary>
    public string? AgentScope { get; init; }

    /// <summary>
    /// The category the memory was saved with (write entries only), for example <c>preference</c>. Null for an entry written before
    /// the field existed and for search and delete entries.
    /// </summary>
    public string? Category { get; init; }

    /// <summary>
    /// The memory tiers the memory was written to (write entries only): the full-text tier is always one, the vector and graph tiers
    /// only while their storage module is active. Null for an entry written before the field existed and for search and delete entries.
    /// </summary>
    public IReadOnlyList<MemoryTierKind>? Tiers { get; init; }

    /// <summary>The entry with <paramref name="tier"/> in its tiers, or the same instance when it is there already.</summary>
    public MemoryAuditEntry WithTier(MemoryTierKind tier)
        => Tiers is { } tiers && tiers.Contains(tier)
            ? this
            : this with { Tiers = (Tiers ?? [MemoryTierKind.FullText]).Append(tier).Distinct().Order().ToArray() };

    /// <summary>The tags the memory was saved with (write entries only); null for an entry written before the field existed.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>The name of the writing agent when the memory was saved (write entries only), a snapshot so the label survives a deleted agent.</summary>
    public string? AgentName { get; init; }
    /// <summary>When the memory of a write entry was deleted; null while it is live. A live write entry is what listing and erasing by user rely on.</summary>
    public DateTimeOffset? DeletedAt { get; init; }

    /// <summary>
    /// The ranking strategy that was resolved for this search operation
    /// (e.g., "ScoreMerge", "ReciprocalRankFusion", "GraphBoosted").
    /// </summary>
    public string? ResolvedStrategy { get; init; }

    /// <summary>
    /// Search entries only: the first returned memory (the best ranked one), scored by each memory tier that found it before any
    /// ranking. The key is the backend name (<c>fulltext</c>, <c>vector</c>, <c>graph</c>) and the value is that tier's own retrieval
    /// score; a tier that did not return the memory has no key. Null when nothing was returned, or when the first memory came only
    /// from the graph recall. An entry stored before this meaning was fixed may be keyed by memory id instead; readers treat the
    /// keys as opaque labels.
    /// </summary>
    public IReadOnlyDictionary<string, double>? PerBackendScores { get; init; }

    /// <summary>
    /// Search entries only: the score the ranking strategy (the fusion of the tiers) gave the first returned memory, before the graph
    /// recall and the rerank. Null when nothing was returned, or when the first memory was added by the graph recall (the ranking did
    /// not score it). It is on the scale of <see cref="ResolvedStrategy"/>, which is not the scale of the tier scores.
    /// </summary>
    public double? FusedScore { get; init; }

    /// <summary>
    /// Search entries only: the score of the first returned memory after ranking, graph recall and rerank, the one the caller sees as
    /// its relevance. Null when nothing was returned. Entries stored before this field existed hold null.
    /// </summary>
    public double? FinalScore { get; init; }

    /// <summary>Search entries only: how many memories the search returned (0 when none). Null for an entry stored before the field existed.</summary>
    public int? ReturnedCount { get; init; }
}
