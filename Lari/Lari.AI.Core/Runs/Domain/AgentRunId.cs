namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// Identifier of an agent run.
/// </summary>
/// <param name="Value">The underlying GUID.</param>
public sealed record AgentRunId(Guid Value)
{
    /// <summary>The empty identifier, which identifies no run.</summary>
    public static readonly AgentRunId Empty = new(Guid.Empty);
    /// <summary>Creates an identifier from a new time-ordered (version 7) GUID.</summary>
    public static AgentRunId Create() => new(Guid.CreateVersion7());
}
