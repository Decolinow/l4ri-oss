using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.AI;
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
    public async Task SearchSkills_WhenNoWordMatchesALargeCatalog_RanksByMeaningWithTheHostsEmbedder()
    {
        var skills = Enumerable.Range(0, 25)
            .Select(index => ReconcileSkill with { Key = $"other.skill{index:00}", Description = "Use when unrelated.", Tags = ["misc"] })
            .Append(ReconcileSkill)
            .ToArray();
        var agent = AgentDefinitions.CreateDefault(
            "finance-agent", "Handles finance requests.", skillBindings: skills.Select(skill => new AgentSkillBinding(skill.Key)).ToArray());
        var runStore = new InMemoryRunStore();
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Running, "test", "tenant-a", DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        var tools = new SkillTools(
            new InMemorySkillCatalog(skills), new InMemorySkillActivationStore(), runStore, new InMemoryAgentRegistry([agent]),
            embeddings: new MeaningEmbeddings());

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "conciliar extrato bancario", TestContext.Current.CancellationToken);

        Assert.StartsWith("No skill matched the words", result, StringComparison.Ordinal);
        Assert.Contains("- finance.reconcile:", result.Split('\n')[1], StringComparison.Ordinal);
    }

    // Texts about banks point one way, everything else the other, in any language.
    private sealed class MeaningEmbeddings : IEmbeddingGeneratorProvider, IEmbeddingGenerator<string, Embedding<float>>
    {
        public IEmbeddingGenerator<string, Embedding<float>> GetGenerator() => this;

        public ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetGeneratorAsync(
            string? moduleName, string? tenantId, CancellationToken cancellationToken = default) => new(this);

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(value => new Embedding<float>(
                value.Contains("banc", StringComparison.OrdinalIgnoreCase) || value.Contains("bank", StringComparison.OrdinalIgnoreCase)
                    ? new float[] { 1, 0 } : new float[] { 0, 1 }))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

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
    public async Task SearchSkills_SaysHowManyMatchesItDoesNotList()
    {
        var keys = Enumerable.Range(1, 13).Select(index => $"finance.reconcile{index:00}").ToArray();
        var (tools, catalog, _, _, runId) = CreateHarness(bindings: keys.Select(key => new AgentSkillBinding(key)).ToArray());
        foreach (var key in keys)
        {
            await catalog.UpsertAsync(ReconcileSkill with { Key = key }, TestContext.Current.CancellationToken);
        }

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "reconcile", TestContext.Current.CancellationToken);

        Assert.Equal(10, result.Split('\n').Count(line => line.StartsWith("- ", StringComparison.Ordinal)));
        Assert.Contains("3 more matching skills were not listed (13 in total)", result);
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

        Assert.DoesNotContain("hr.onboarding", result, StringComparison.Ordinal);
        Assert.Contains("finance.reconcile", result);
    }

    [Fact]
    public async Task SearchSkills_WhenAgentHasNoBindings_ReturnsClearMessage()
    {
        var (tools, _, _, _, runId) = CreateHarness(bindings: []);

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "anything", TestContext.Current.CancellationToken);

        Assert.Equal("No skills are associated with this agent.", result);
    }

    private static async Task<(SkillTools Tools, AgentRunId RunId)> HarnessWith(params SkillDefinition[] skills)
    {
        var catalog = new InMemorySkillCatalog(skills);
        var agent = AgentDefinitions.CreateDefault(
            "a", "d", skillBindings: skills.Select(skill => new AgentSkillBinding(skill.Key)).ToList());
        var runStore = new InMemoryRunStore();
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(new AgentRun(
            runId, agent.Id, agent.VersionId, AgentRunState.Running, "test", "tenant-a", DateTimeOffset.UtcNow));
        return (new SkillTools(catalog, new InMemorySkillActivationStore(), runStore, new InMemoryAgentRegistry([agent])), runId);
    }

    private static SkillDefinition Skill(string key, string description, params string[] tags) => new()
    {
        TenantId = string.Empty, Key = key, Description = description, Instructions = "x", Tags = tags,
    };

    [Fact]
    public async Task SearchSkills_MatchesWholeWords_AndIgnoresFillerWords()
    {
        var (tools, runId) = await HarnessWith(
            Skill("report.write", "Drafts a weekly report", "writing"),
            Skill("travel.plan", "Plans a trip to another town; the answer is in the other place with a heart on it"));

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "how to write a report", TestContext.Current.CancellationToken);

        Assert.Equal("- report.write: Drafts a weekly report", result);
    }

    [Fact]
    public async Task SearchSkills_WeighsKeyAndTagsAboveDescription_AndIgnoresAccents()
    {
        var (tools, runId) = await HarnessWith(
            Skill("a.notes", "Helps with invoice questions"),
            Skill("z.invoice", "Other", "fatura"));

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "invoice fátura", TestContext.Current.CancellationToken);

        Assert.StartsWith("- z.invoice", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchSkills_WhenNothingMatchesAndTheCatalogIsSmall_ReturnsTheWholeIndex()
    {
        var (tools, runId) = await HarnessWith(Skill("a.one", "First"), Skill("b.two", "Second"));

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "relatório mensal", TestContext.Current.CancellationToken);

        Assert.Contains("- a.one: First", result);
        Assert.Contains("- b.two: Second", result);
    }

    [Fact]
    public async Task SearchSkills_WhenNothingMatchesAndTheCatalogIsLarge_SaysSo()
    {
        var (tools, runId) = await HarnessWith(
            Enumerable.Range(0, 21).Select(index => Skill($"s.k{index}", $"Description {index}")).ToArray());

        var result = await tools.SearchSkills(
            Context(runId, SkillTools.SearchSkillsToolName), "relatório mensal", TestContext.Current.CancellationToken);

        Assert.Equal("No matching skill found.", result);
    }

    [Theory]
    [InlineData("conciliação do extrato bancário")]
    [InlineData("CONCILIAR extrato")]
    [InlineData("preciso fazer a conciliacao")]
    public async Task SearchSkills_FindsAnEnglishSkillByItsPortugueseNameAndTags_WithOrWithoutAccents(string query)
    {
        var (tools, catalog, _, _, runId) = CreateHarness();
        await catalog.UpsertAsync(
            ReconcileSkill with { DisplayName = "Conciliação bancária", Tags = ["finance", "extrato", "conciliar"] },
            TestContext.Current.CancellationToken);

        var result = await tools.SearchSkills(Context(runId, SkillTools.SearchSkillsToolName), query, TestContext.Current.CancellationToken);

        Assert.Contains("- finance.reconcile:", result, StringComparison.Ordinal);
    }
}
