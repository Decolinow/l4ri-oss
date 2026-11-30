using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using System.ComponentModel;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Built-in <c>search_skills</c>/<c>read_skill</c> tools. Only offered to an agent with at
/// least one <see cref="AgentDefinition.SkillBindings"/> entry —
/// <see cref="Lari.AI.Runtime.Agents.Application.InMemoryAgentRuntime.GetAIFunctionsAsync"/>
/// adds both tool names when that list is non-empty. <c>read_skill</c>'s
/// only side effect is recording activation in <see cref="ISkillActivationStore"/>;
/// placeholder expansion of the returned instructions and the resulting
/// tool-set expansion both happen elsewhere in the runtime, not here.
/// </summary>
public sealed class SkillTools(
    ISkillCatalog skillCatalog,
    ISkillActivationStore activationStore,
    IRunStore runStore,
    IAgentRegistry agentRegistry,
    IChatSessionStore? sessionStore = null,
    int maxActiveSkillsPerConversation = RuntimeLimits.DefaultMaxActiveSkillsPerConversation)
{
    /// <summary>Name of the tool that searches skills.</summary>
    public const string SearchSkillsToolName = "search_skills";
    /// <summary>Name of the tool that loads a skill.</summary>
    public const string ReadSkillToolName = "read_skill";

    private const string NotAvailableMessage =
        "That skill is not available for this agent.";

    private const string ConversationLimitPrefix = "This conversation already has ";

    /// <summary>
    /// True when <paramref name="response"/> is the refusal <c>read_skill</c> returns when the conversation already holds the most
    /// active skills it may. Such a read activated nothing.
    /// </summary>
    public static bool IsConversationLimitRefusal(string response)
        => response.StartsWith(ConversationLimitPrefix, StringComparison.Ordinal);

    /// <summary>The <c>search_skills</c> tool: finds skills of the agent that match the query.</summary>
    [LariTool(
        SearchSkillsToolName, Annotation = "Looking for a skill for ${query}",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Searches this agent's associated skill catalog for a skill matching the query. Returns candidate skill keys and one-line descriptions only — call read_skill with the chosen key to load its full instructions and tools.")]
    public async Task<string> SearchSkills(
        ToolInvocationContext context,
        [Description("The task or question to find a matching skill for.")] string query,
        CancellationToken cancellationToken = default)
    {
        var agent = await ResolveAgentAsync(context, cancellationToken);
        var boundKeys = BoundSkillKeys(agent);
        if (boundKeys.Count == 0)
        {
            return "No skills are associated with this agent.";
        }

        var catalog = await skillCatalog.ListAsync(context.TenantId, cancellationToken: cancellationToken);
        var terms = query.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var matches = catalog
            .Where(skill => skill.IsEnabled && boundKeys.Contains(skill.Key))
            .Select(skill => (Skill: skill, Score: Score(skill, terms)))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Skill.Key, StringComparer.Ordinal)
            .Take(5)
            .Select(candidate => $"- {candidate.Skill.Key}: {candidate.Skill.Description}")
            .ToList();

        return matches.Count == 0
            ? "No matching skill found."
            : string.Join('\n', matches);
    }

    /// <summary>
    /// The <c>read_skill</c> tool: loads the instructions of a skill and grants the tools it declares.
    /// </summary>
    [LariTool(
        ReadSkillToolName, Annotation = "Loading skill ${key}",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Loads a skill's full instructions by key and grants access to the tools it declares for the rest of this conversation, so a skill read in an earlier turn does not need to be read again. Call this only after search_skills (or the skill index) identifies the right key — do not read a skill speculatively.")]
    public async Task<string> ReadSkill(
        ToolInvocationContext context,
        [Description("The exact skill key to load, as returned by search_skills or listed in the skill index.")] string key,
        CancellationToken cancellationToken = default)
    {
        var agent = await ResolveAgentAsync(context, cancellationToken);
        var binding = agent?.SkillBindings.FirstOrDefault(candidate =>
            candidate.IsEnabled && string.Equals(candidate.SkillKey, key.Trim(), StringComparison.OrdinalIgnoreCase));
        if (binding is null)
        {
            return NotAvailableMessage;
        }

        var skill = await skillCatalog.GetAsync(key, context.TenantId, cancellationToken);
        if (skill is null || !skill.IsEnabled)
        {
            return NotAvailableMessage;
        }

        // The conversation keeps the skill: the session record is what a later run of the same session restores. A run without a
        // session (a one-off run, a delegated child, which has none of its own) and a limit of 0 keep the skill for this run only.
        if (sessionStore is not null
            && maxActiveSkillsPerConversation > 0
            && Guid.TryParse(context.SessionId, out var sessionId))
        {
            var outcome = await sessionStore.ActivateSkillAsync(
                sessionId,
                context.TenantId,
                new SessionSkillActivation(agent!.Id, skill.Key, skill.Version, skill.TenantId ?? string.Empty, DateTimeOffset.UtcNow),
                maxActiveSkillsPerConversation,
                cancellationToken);
            if (outcome == SkillActivationOutcome.LimitReached)
            {
                return $"{ConversationLimitPrefix}{maxActiveSkillsPerConversation} active skills, the most it can hold, so '{skill.Key}' was not loaded. Continue with the skills already active.";
            }
        }

        await activationStore.ActivateAsync(context.RunId, skill.Key, cancellationToken);
        return skill.Instructions;
    }

    private async Task<AgentDefinition?> ResolveAgentAsync(
        ToolInvocationContext context, CancellationToken cancellationToken)
    {
        var run = await runStore.GetAsync(context.RunId, context.TenantId, cancellationToken);
        if (run is null)
        {
            return null;
        }

        return await agentRegistry.GetAsync(run.AgentId, run.TenantId, null, cancellationToken);
    }

    private static HashSet<string> BoundSkillKeys(AgentDefinition? agent) =>
        agent is null
            ? []
            : agent.SkillBindings
                .Where(binding => binding.IsEnabled)
                .Select(binding => binding.SkillKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static int Score(SkillDefinition skill, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0)
        {
            return 0;
        }

        var haystack = $"{skill.Key} {skill.DisplayName} {skill.Description} {string.Join(' ', skill.Tags)}";
        return terms.Count(term => haystack.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}
