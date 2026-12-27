using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Runtime.Plans.Planning;
using Lari.AI.Runtime.Plans.Verification;
using Xunit;

namespace Lari.AI.Runtime.Tests.Plans.Planning;

/// <summary>Which client and model the planner asks, and what a finished plan says.</summary>
public sealed class PlanModelTargetTests
{
    private static Task<(string? Client, string Model)> Resolve(PlanPlanningOptions options, string model = PlanConstants.DefaultPlannerModel)
        => PlanModelTarget.ResolveAsync(options, null, "t1", null, model, TestContext.Current.CancellationToken);

    [Fact]
    public async Task TheDefaultAgentsClient_IsAsked_WithTheBuiltInModelOnAnthropic()
        => Assert.Equal(("anthropic", PlanConstants.DefaultPlannerModel),
            await Resolve(new() { ChatClientName = "anthropic", ModelId = "claude-haiku-5-5" }));

    [Fact]
    public async Task AnotherProvider_GetsItsOwnModel_UnlessAPersonChoseOne()
    {
        var options = new PlanPlanningOptions { ChatClientName = "openrouter", ModelId = "some/model" };

        Assert.Equal(("openrouter", "some/model"), await Resolve(options));
        Assert.Equal(("openrouter", "chosen/model"), await Resolve(options, "chosen/model"));
    }

    [Fact]
    public void TheSeedStamp_CoversPlans_AndStillAcceptsOlderStamps()
    {
        var off = new AgentDefinition
        {
            Id = AgentId.Create(), VersionId = AgentVersionId.Create(), Name = "Director", Description = "d", TenantId = "t1"
        };
        var on = off with { AllowPlans = true };
        var stamped = on with { SeedContentHash = AgentDefinitions.ComputeSeedContentHash(on) };

        Assert.NotEqual(AgentDefinitions.ComputeSeedContentHash(off), AgentDefinitions.ComputeSeedContentHash(on));
        Assert.False(AgentDefinitions.MatchesItsSeed(stamped with { AllowPlans = false }));
        Assert.True(AgentDefinitions.MatchesItsSeed(on with { SeedContentHash = AgentDefinitions.ComputeSeedContentHash(off) }));
    }

    [Fact]
    public void TheReport_InPortuguese_NamesNoUser()
    {
        var plan = new WorkPlan("p1", "t1", "u1", "Plano", "Escrever.", Guid.NewGuid(), DateTimeOffset.UnixEpoch)
        {
            ApprovedBy = "6f9c0000-user"
        };

        var report = PlanFinalReport.Build(plan, DateTimeOffset.UnixEpoch.AddSeconds(172), "pt-BR");

        Assert.Contains("Objetivo: Escrever.", report, StringComparison.Ordinal);
        Assert.Contains("Tempo: 2 min 52 s", report, StringComparison.Ordinal);
        Assert.Contains("aprovado por uma pessoa", report, StringComparison.Ordinal);
        Assert.DoesNotContain("6f9c0000", report, StringComparison.Ordinal);
    }

    [Fact]
    public void TheReport_NamesWhoApproved_WhenTheNameIsKnown()
    {
        var plan = new WorkPlan("p1", "t1", "u1", "Plano", "Escrever.", Guid.NewGuid(), DateTimeOffset.UnixEpoch)
        {
            ApprovedBy = "6f9c0000-user"
        };

        var report = PlanFinalReport.Build(plan, DateTimeOffset.UnixEpoch, "pt-BR", "Pessoa Teste");

        Assert.Contains("aprovado por Pessoa Teste", report, StringComparison.Ordinal);
    }

    [Fact]
    public void TheReport_ShowsTheWholeSummaryAndNoTaskId()
    {
        var summary = new string('a', 600) + " **Channel:** end";
        var plan = new WorkPlan("p1", "t1", "u1", "Plan", "Write.", Guid.NewGuid(), DateTimeOffset.UnixEpoch)
        {
            Tasks =
            [
                new PlanTask("t7", "Write the text", "Write it.", new PlanAssignee(PlanAssigneeKind.Self))
                {
                    Status = PlanTaskStatus.Done,
                    Outputs = new PlanTaskOutputs(summary)
                }
            ]
        };

        var report = PlanFinalReport.Build(plan, DateTimeOffset.UnixEpoch, "en");

        Assert.Contains(summary, report, StringComparison.Ordinal);
        Assert.Contains("## Write the text: Done", report, StringComparison.Ordinal);
        Assert.DoesNotContain("t7", report, StringComparison.Ordinal);
    }
}
