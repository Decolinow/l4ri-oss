using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Placeholders.Application;

public sealed class AgentSkillIndexPlaceholderProviderTests
{
    private static SkillDefinition ReconcileSkill => new()
    {
        TenantId = string.Empty,
        Key = "finance.reconcile",
        Description = "Use when the user asks to reconcile a bank statement.",
        Instructions = "SECRET RECIPE: do not leak into the index.",
    };

    [Fact]
    public async Task ResolveAsync_ForAgentWithNoSkillBindings_ReturnsClearFallback()
    {
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant");
        var provider = new AgentSkillIndexPlaceholderProvider(
            new InMemoryAgentRegistry([agent]), new InMemorySkillCatalog());

        var result = await Substitute(provider, agent);

        Assert.Equal("- no skills are associated with this agent", result);
    }

    [Fact]
    public async Task ResolveAsync_ListsKeyAndDescriptionOnly_NeverInstructions()
    {
        var agent = AgentDefinitions.CreateDefault(
            "finance-agent",
            "Handles finance requests.",
            skillBindings: [new AgentSkillBinding("finance.reconcile")]);
        var provider = new AgentSkillIndexPlaceholderProvider(
            new InMemoryAgentRegistry([agent]), new InMemorySkillCatalog([ReconcileSkill]));

        var result = await Substitute(provider, agent);

        Assert.Equal($"- finance.reconcile: {ReconcileSkill.Description}", result);
        Assert.DoesNotContain("SECRET RECIPE", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveAsync_LeavesOutAPreActivatedSkill_BecauseItIsAlreadyInThePrompt()
    {
        var other = ReconcileSkill with { Key = "finance.report", Description = "Use when a report is asked for." };
        var agent = AgentDefinitions.CreateDefault(
            "finance-agent",
            "Handles finance requests.",
            skillBindings: [new AgentSkillBinding("finance.reconcile") { PreActivated = true }, new AgentSkillBinding("finance.report")]);
        var provider = new AgentSkillIndexPlaceholderProvider(
            new InMemoryAgentRegistry([agent]), new InMemorySkillCatalog([ReconcileSkill, other]));

        var result = await Substitute(provider, agent);

        Assert.Equal("- finance.report: Use when a report is asked for.", result);
    }

    [Fact]
    public async Task ResolveAsync_SkipsDisabledBindingsAndDisabledSkills()
    {
        var disabledSkill = ReconcileSkill with { Key = "finance.disabled-skill", IsEnabled = false };
        var agent = AgentDefinitions.CreateDefault(
            "finance-agent",
            "Handles finance requests.",
            skillBindings:
            [
                new AgentSkillBinding("finance.reconcile") { IsEnabled = false },
                new AgentSkillBinding("finance.disabled-skill"),
            ]);
        var provider = new AgentSkillIndexPlaceholderProvider(
            new InMemoryAgentRegistry([agent]),
            new InMemorySkillCatalog([ReconcileSkill, disabledSkill]));

        var result = await Substitute(provider, agent);

        Assert.Equal("- no skills are associated with this agent", result);
    }

    private static async Task<string> Substitute(AgentSkillIndexPlaceholderProvider provider, AgentDefinition agent)
    {
        var service = DefaultPlaceholderTextSubstitutionService.CreateDefault(
            new InMemoryPlaceholderRegistry(),
            null,
            runtimeProviders: [provider]);

        var context = new PlaceholderResolutionContext
        {
            RunId = AgentRunId.Create(),
            AgentId = agent.Id,
            AgentName = agent.Name,
            TenantId = "tenant-a",
            UserId = "user-a",
            Trust = PlaceholderTrust.OperatorTemplate
        };

        return await service.SubstituteAsync("${{agent.skillIndex}}", context, TestContext.Current.CancellationToken);
    }
}
