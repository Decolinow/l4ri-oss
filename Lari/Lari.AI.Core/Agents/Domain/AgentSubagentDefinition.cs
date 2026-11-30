namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// A sub-agent defined inline in an agent definition.
/// </summary>
/// <param name="Name">Name of the sub-agent.</param>
/// <param name="Description">What the sub-agent does.</param>
public sealed record AgentSubagentDefinition(
    string Name,
    string Description)
{
    /// <summary>Instructions for the sub-agent; <c>null</c> uses the parent's.</summary>
    public string? SystemPrompt { get; init; }
    /// <summary>Free-form labels of the sub-agent. Empty by default.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
}
