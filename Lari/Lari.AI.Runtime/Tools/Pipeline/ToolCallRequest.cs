using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>One tool call asked for by any origin.</summary>
public sealed record ToolCallRequest(ToolInvocationContext Invocation, ToolCallOrigin Origin)
{
    /// <summary>Fallback descriptor source (<c>agent.Tools</c>) for names no registry knows.</summary>
    public AgentDefinition? Agent { get; init; }

    /// <summary>Names the caller may use; <c>null</c> means no visibility filter.</summary>
    public IReadOnlyCollection<string>? VisibleToolNames { get; init; }

    /// <summary>A decision already taken, if any.</summary>
    public ToolCallApproval? Approval { get; init; }

    /// <summary>Ask for approval of every call that is not read-only, whatever the tool says: a run repeated from a step.</summary>
    public bool RequireApprovalForChanges { get; init; }

    /// <summary>Tools that <see cref="RequireApprovalForChanges"/> does not apply to.</summary>
    public IReadOnlyList<string>? ChangeToolsWithoutApproval { get; init; }

    /// <summary>The most characters of a result that stay inline; a longer or longer-lined result is truncated or saved to a file.</summary>
    public int MaxInlineCharacters { get; init; } = ToolResponseLimits.DefaultMaxCharacters;

    /// <summary>
    /// The time limit of the call when the tool declares none, replacing the runtime's per-call limit (which protects the model turn). Set
    /// for a background action, which runs outside the turn; <c>null</c> keeps the runtime's limit. A tool's own timeout always applies.
    /// </summary>
    public TimeSpan? ExecutionTimeout { get; init; }

    /// <summary>
    /// The per-call limit of a call inside the model turn, replacing the runtime's: the agent's limit for this tool, else the run's.
    /// <see cref="TimeSpan.Zero"/> means no limit; <c>null</c> keeps the runtime's.
    /// </summary>
    public TimeSpan? TurnTimeLimit { get; init; }
}
