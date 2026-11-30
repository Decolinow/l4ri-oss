using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.BuiltIn;

public sealed class SkillToolsTests
{
    private static SkillDefinition ReconcileSkill => new()
    {
        TenantId = string.Empty,
        Key = "finance.reconcile",
        Description = "Use when the user asks to reconcile a bank statement.",
        Instructions = "SECRET RECIPE: call read_bank_statement then match invoices.",
        AllowedTools = ["search_invoices"],
        Tags = ["finance", "reconciliation"],
    };

    private static (SkillTools Tools, InMemorySkillCatalog Catalog, InMemorySkillActivationStore Activations, AgentDefinition Agent, AgentRunId RunId)
        CreateHarness(IReadOnlyList<AgentSkillBinding>? bindings = null)
    {
        var catalog = new InMemorySkillCatalog([ReconcileSkill]);
        var activations = new InMemorySkillActivationStore();
        var agent = AgentDefinitions.CreateDefault(
            "finance-agent",
            "Handles finance requests.",
            skillBindings: bindings ?? [new AgentSkillBinding("finance.reconcile")]);
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var runStore = new InMemoryRunStore();
        var runId = AgentRunId.Create();
        runStore.CreateAsync(new AgentRun(
            runId, agent.Id, agent.VersionId, AgentRunState.Running, "test", "tenant-a", DateTimeOffset.UtcNow))
            .AsTask().Wait();

        var tools = new SkillTools(catalog, activations, runStore, agentRegistry);
        return (tools, catalog, activations, agent, runId);
    }

    private static ToolInvocationContext Context(AgentRunId runId, string toolName, string arguments = "{}")
        => new(Guid.NewGuid().ToString(), toolName, arguments, runId, "tenant-a");

    [Fact]
    public async Task ReadSkill_ForABoundKey_ReturnsInstructionsAndActivatesTheSkill()
    {
        var (tools, _, activations, _, runId) = CreateHarness();

        var result = await tools.ReadSkill(
            Context(runId, SkillTools.ReadSkillToolName), "finance.reconcile", TestContext.Current.CancellationToken);

        Assert.Equal(ReconcileSkill.Instructions, result);
        var activated = await activations.GetActivatedSkillKeysAsync(runId, TestContext.Current.CancellationToken);
        Assert.Contains("finance.reconcile", activated);
    }

    [Fact]
    public async Task ReadSkill_ForAKeyNotBoundToTheAgent_ReturnsGenericDenialWithoutLeakingCatalogContent()
    {
        var (tools, catalog, activations, agent, runId) = CreateHarness();
        await catalog.UpsertAsync(
            ReconcileSkill with { Key = "hr.onboarding", Description = "Secret onboarding steps.", Instructions = "SECRET onboarding instructions." },
            TestContext.Current.CancellationToken);

        var result = await tools.ReadSkill(
            Context(runId, SkillTools.ReadSkillToolName), "hr.onboarding", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("SECRET", result, StringComparison.Ordinal);
        Assert.DoesNotContain("onboarding", result, StringComparison.OrdinalIgnoreCase);
        var activated = await activations.GetActivatedSkillKeysAsync(runId, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("hr.onboarding", activated);
    }

    [Fact]
    public async Task ReadSkill_ForAnUnknownKey_ReturnsGenericDenial()
    {
        var (tools, _, _, _, runId) = CreateHarness();

        var result = await tools.ReadSkill(
            Context(runId, SkillTools.ReadSkillToolName), "does.not-exist", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("does.not-exist", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadSkill_ForADisabledBinding_ReturnsGenericDenial()
    {
        var (tools, _, activations, _, runId) = CreateHarness(
            bindings: [new AgentSkillBinding("finance.reconcile") { IsEnabled = false }]);

        var result = await tools.ReadSkill(
            Context(runId, SkillTools.ReadSkillToolName), "finance.reconcile", TestContext.Current.CancellationToken);

        Assert.Equal("That skill is not available for this agent.", result);
        var activated = await activations.GetActivatedSkillKeysAsync(runId, TestContext.Current.CancellationToken);
        Assert.Empty(activated);
    }

    [Fact]
    public async Task SearchSkills_ReturnsKeyAndDescriptionOnly_NeverInstructions()
    {
        var (tools, _, _, _, runId) = CreateHarness();

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "reconcile bank statement", TestContext.Current.CancellationToken);

        Assert.Contains("finance.reconcile", result);
        Assert.Contains(ReconcileSkill.Description, result);
        Assert.DoesNotContain("SECRET RECIPE", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchSkills_MatchesTheSkillKeyUsingWhitespaceSeparatedTerms()
    {
        var (tools, _, _, _, runId) = CreateHarness();

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName),
            "finance\treconcile",
            TestContext.Current.CancellationToken);

        Assert.Contains("finance.reconcile", result);
    }

    [Fact]
    public async Task SearchSkills_OnlyConsidersSkillsBoundToTheAgent()
    {
        var (tools, catalog, _, _, runId) = CreateHarness();
        await catalog.UpsertAsync(
            new SkillDefinition
            {
                TenantId = string.Empty,
                Key = "hr.onboarding",
                Description = "Use when the user asks to onboard a new hire.",
                Instructions = "Onboard steps.",
            },
            TestContext.Current.CancellationToken);

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "onboard new hire", TestContext.Current.CancellationToken);

        Assert.Equal("No matching skill found.", result);
    }

    [Fact]
    public async Task SearchSkills_WhenAgentHasNoBindings_ReturnsClearMessage()
    {
        var (tools, _, _, _, runId) = CreateHarness(bindings: []);

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "anything", TestContext.Current.CancellationToken);

        Assert.Equal("No skills are associated with this agent.", result);
    }
}
