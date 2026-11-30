using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Skills.Ports;

/// <summary>
/// Per-run record of which catalog skills an agent has read via
/// <c>read_skill</c>. Consulted when the runtime assembles the tool list
/// for the next model turn, so a skill's <c>AllowedTools</c> become
/// available only after the agent has actually loaded it. State is scoped
/// to the run and does not need to outlive it. What survives the run is the
/// per-conversation record, <see cref="Lari.AI.Core.Conversations.Domain.ChatSession.ActiveSkills"/>,
/// which <c>read_skill</c> writes when the session limit
/// (<see cref="Lari.AI.Core.Runs.Domain.RuntimeLimits.MaxActiveSkillsPerConversation"/>) is above zero; the runtime merges both
/// when it builds the tool list.
/// </summary>
public interface ISkillActivationStore
{
    /// <summary>The keys of the skills read in <paramref name="runId"/>; empty when none.</summary>
    ValueTask<IReadOnlySet<string>> GetActivatedSkillKeysAsync(
        AgentRunId runId,
        CancellationToken cancellationToken = default);

    /// <summary>Marks <paramref name="skillKey"/> as read in <paramref name="runId"/>. Idempotent.</summary>
    ValueTask ActivateAsync(
        AgentRunId runId,
        string skillKey,
        CancellationToken cancellationToken = default);

    /// <summary>Drops the record of <paramref name="runId"/>, normally when the run ends.</summary>
    ValueTask ClearAsync(
        AgentRunId runId,
        CancellationToken cancellationToken = default);
}
