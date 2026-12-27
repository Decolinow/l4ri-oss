namespace Lari.AI.Core.Memory.Domain;

/// <summary>One memory a user owns, as every tier stores it. Memories are scoped by tenant and user; no other user of the tenant can read them.</summary>
/// <param name="Id">The memory id: a fresh id, or one derived from the idempotency key of the save.</param>
/// <param name="Content">The text, at most 4000 characters.</param>
/// <param name="TenantId">The owning tenant.</param>
/// <param name="UserId">The owning user.</param>
/// <param name="SessionId">The session the memory was saved in.</param>
/// <param name="RunId">The run that saved it.</param>
/// <param name="Category">A short free-text label such as <c>preference</c>, at most 64 characters.</param>
/// <param name="Importance">Importance on the scale 1 (minor) to 5 (critical).</param>
/// <param name="Reason">Why the memory was worth keeping, at most 500 characters.</param>
/// <param name="CreatedAt">When the memory was saved (UTC).</param>
/// <param name="References">Ids or keys of the sources the memory points at; null when it has none.</param>
/// <param name="Tags">The normalized tags (see <see cref="MemoryTags"/>); null when it has none.</param>
public sealed record UserMemory(
    string Id,
    string Content,
    string TenantId,
    string UserId,
    string SessionId,
    string RunId,
    string Category,
    int Importance,
    string Reason,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string>? References = null,
    IReadOnlyList<string>? Tags = null)
{
    /// <summary>The agent the memory is private to, as <see cref="MemoryVisibility.ScopeOf"/> writes it; null when every agent of the user may recall it.</summary>
    public string? AgentScope { get; init; }

    /// <summary>When the memory was last changed; null when it never was. <see cref="CreatedAt"/> does not move on a change.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Set on the answer of a save that found the same fact already stored, so no new memory was created.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AlreadyExisted { get; init; }
}
