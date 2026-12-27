using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Identity;

public sealed class TenantRunLimitsToolTests
{
    [Fact]
    public void Resolve_TakesTheAgentsToolTimeThenTheOrganizationsOtherLimits()
    {
        var tenant = new TenantRunLimits { MaxToolSeconds = 120, MaxParallelToolCalls = 2, MaxChildAgents = 0, ModelCallRetries = 3, MaxActiveSkills = 1, MaxParallelDelegations = 1 };
        var agent = AgentDefinitions.CreateDefault("Writer", "Writes.") with { MaxToolSeconds = 30 };

        var limits = TenantRunLimits.Resolve(RuntimeLimits.Default, tenant, agent);

        Assert.Equal(TimeSpan.FromSeconds(30), limits.MaxIndividualToolDuration);
        Assert.Equal(2, limits.MaxParallelToolCalls);
        Assert.Equal(1, limits.MaxParallelDelegations);
        Assert.Equal(0, limits.MaxChildAgents);
        Assert.Equal(1, limits.MaxActiveSkillsPerConversation);
        Assert.Equal(3, limits.ModelCallRetries);
    }

    [Theory]
    [InlineData(TenantRunLimits.MinSystemPromptLength - 1)]
    [InlineData(TenantRunLimits.MaxSystemPromptLengthCeiling + 1)]
    public void Validate_RefusesAnInstructionCeilingOutOfRange(int length)
        => Assert.NotNull(new TenantRunLimits { MaxSystemPromptLength = length }.Validate());

    [Fact]
    public void ToolLimits_RefuseARepeatedToolAndValuesOutOfRange()
    {
        Assert.Null(AgentToolLimit.Validate([new() { ToolName = "a", MaxCalls = 0, TimeoutSeconds = 600 }]));
        Assert.NotNull(AgentToolLimit.Validate([new() { ToolName = "a" }, new() { ToolName = "A" }]));
        Assert.NotNull(AgentToolLimit.Validate([new() { ToolName = "a", TimeoutSeconds = 601 }]));
        Assert.NotNull(AgentToolLimit.Validate([new() { ToolName = " " }]));
    }
}
