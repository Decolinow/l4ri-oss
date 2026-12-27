using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Idempotently installs or migrates the shared built-in DefaultAgent in any
/// host that uses the library's agent registry.
/// </summary>
public sealed class DefaultAgentRegistrationService(IMutableAgentRegistry registry)
{
    /// <summary>Registers the default agent when it is not registered yet and returns it.</summary>
    public async ValueTask<AgentDefinition> EnsureRegisteredAsync(
        DefaultAgentOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var desired = DefaultAgentDefinitionFactory.Create(options);
        var registered = await registry.ListAsync(string.Empty, cancellationToken);
        var existing = registered.FirstOrDefault(agent =>
            agent.Kind == AgentKind.BuiltInDefaultOrchestrator
            && string.IsNullOrWhiteSpace(agent.TenantId))
            ?? registered.FirstOrDefault(agent =>
                agent.Name.Equals(DefaultAgentDefinitionFactory.Name, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(agent.TenantId));

        if (existing is null)
        {
            await registry.RegisterAsync(desired, cancellationToken);
            return desired;
        }

        if (IsCurrent(existing, desired))
        {
            return existing;
        }

        // Which collections the agent may search is configuration, not part of the built-in definition: a migration keeps it.
        var migrated = desired with
        {
            Id = existing.Id,
            KnowledgeBases = existing.KnowledgeBases,
            CreatedAt = DateTimeOffset.UtcNow
        };
        await registry.RegisterAsync(migrated, cancellationToken);
        return migrated;
    }

    private static bool IsCurrent(AgentDefinition current, AgentDefinition desired)
        => current.Kind == desired.Kind
        && current.DelegationMode == desired.DelegationMode
        && current.IsEnabled == desired.IsEnabled
        && current.OwnerModule == desired.OwnerModule
        && current.AutoDelegateToAllAgents == desired.AutoDelegateToAllAgents
        && current.SystemPrompt == desired.SystemPrompt
        && current.ChatClientName == desired.ChatClientName
        && current.ModelId == desired.ModelId
        && current.SkillBindings.Select(binding => binding.SkillKey)
            .SequenceEqual(desired.SkillBindings.Select(binding => binding.SkillKey), StringComparer.OrdinalIgnoreCase)
        && current.SkillBindings.All(binding =>
            desired.SkillBindings.FirstOrDefault(candidate =>
                candidate.SkillKey.Equals(binding.SkillKey, StringComparison.OrdinalIgnoreCase)) is { } desiredBinding
            && binding.IsEnabled == desiredBinding.IsEnabled
            && binding.PreActivated == desiredBinding.PreActivated
            && (binding.ToolOverride ?? Array.Empty<string>())
                .SequenceEqual(desiredBinding.ToolOverride ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase))
        && current.Tools.Select(tool => tool.Name)
            .SequenceEqual(desired.Tools.Select(tool => tool.Name), StringComparer.OrdinalIgnoreCase);
}
