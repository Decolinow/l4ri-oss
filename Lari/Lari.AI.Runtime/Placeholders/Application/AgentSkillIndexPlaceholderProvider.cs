using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Skills.Ports;

namespace Lari.AI.Runtime.Placeholders.Application;

/// <summary>
/// Resolves <c>${{agent.skillIndex}}</c> to the calling agent's enabled
/// <see cref="Lari.AI.Core.Agents.Domain.AgentSkillBinding"/> entries as
/// <c>- {key}: {description}</c> lines — name and one-line description only,
/// never a skill's <c>Instructions</c> body, and without the skills the agent has pre-activated (they are already loaded). Available to any agent, not only the built-in DefaultAgent; a
/// custom agent's <c>SystemPrompt</c> opts in by referencing the placeholder,
/// the same way <c>${{defaultAgent.routingContext}}</c> works.
/// </summary>
public sealed class AgentSkillIndexPlaceholderProvider(
    IAgentRegistry agentRegistry,
    ISkillCatalog skillCatalog) : IRuntimePlaceholderProvider
{
    private const string PlaceholderName = "agent.skillIndex";

    /// <inheritdoc />
    public IReadOnlyList<PlaceholderDescriptor> Descriptors { get; } =
    [
        new()
        {
            Name = PlaceholderName,
            Description = "Enabled skill names and descriptions associated with the current agent.",
            OwnerModule = "Agent skills"
        }
    ];

    /// <inheritdoc />
    public bool CanResolve(string name) =>
        name.Equals(PlaceholderName, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async ValueTask<string?> ResolveAsync(
        string name,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (!CanResolve(name))
        {
            return null;
        }

        var agent = await agentRegistry.GetAsync(context.AgentId, context.TenantId, null, cancellationToken);
        // A pre-activated skill is already in the prompt: listing it again would only repeat it.
        var bindings = agent?.SkillBindings.Where(binding => binding.IsEnabled && !binding.PreActivated).ToArray() ?? [];
        if (bindings.Length == 0)
        {
            return "- no skills are associated with this agent";
        }

        var lines = new List<string>();
        foreach (var binding in bindings)
        {
            var skill = await skillCatalog.GetAsync(binding.SkillKey, context.TenantId, cancellationToken);
            if (skill is null || !skill.IsEnabled)
            {
                continue;
            }

            lines.Add($"- {skill.Key}: {skill.Description}");
        }

        return lines.Count == 0
            ? "- no skills are associated with this agent"
            : string.Join('\n', lines);
    }
}
