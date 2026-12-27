namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// Version ids of agent drafts under test: a definition a person who manages agents tries before saving it. The id carries a
/// marker no time-ordered version id has, so a run of a draft is never resolved to the saved agent.
/// </summary>
public static class AgentDraftVersions
{
    private const string Marker = "d4af7000";

    /// <summary>A new draft version id.</summary>
    public static AgentVersionId Create() => new(Guid.Parse(Marker + Guid.NewGuid().ToString("N")[Marker.Length..]));

    /// <summary><paramref name="versionId"/> when it names a draft; null for a saved version, which readers resolve as current.</summary>
    public static AgentVersionId? PinOf(AgentVersionId? versionId)
        => versionId is not null && versionId.Value.ToString("N").StartsWith(Marker, StringComparison.Ordinal) ? versionId : null;
}
