namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// Identifier of one version of an agent definition. A new version is issued whenever the definition changes.
/// </summary>
/// <param name="Value">The underlying GUID.</param>
public sealed record AgentVersionId(Guid Value)
{
    /// <summary>Creates an identifier from a new time-ordered (version 7) GUID.</summary>
    public static AgentVersionId Create() => new(Guid.CreateVersion7());
}
