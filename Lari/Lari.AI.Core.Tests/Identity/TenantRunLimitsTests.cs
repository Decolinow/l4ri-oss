using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Identity;

public sealed class TenantRunLimitsTests
{
    private static AgentDefinition Agent() => AgentDefinitions.CreateDefault("Writer", "Writes.");

    [Fact]
    public void ALowerAgentValueWinsOverTheOrganizationWhichWinsOverTheHost()
    {
        var tenant = new TenantRunLimits { MaxRunSeconds = 60, MaxRunCostUsd = 2m, MaxToolCalls = 4 };

        var limits = TenantRunLimits.Resolve(RuntimeLimits.Default, tenant, Agent() with { MaxRunSeconds = 30 });

        Assert.Equal(TimeSpan.FromSeconds(30), limits.MaxExecutionDuration);
        Assert.Equal(2m, limits.MaxRunCostUsd);
        Assert.Equal(4, limits.MaxToolCalls);
        Assert.Equal(RuntimeLimits.Default.MaxDelegationDepth, limits.MaxDelegationDepth);
        Assert.Equal(RuntimeLimits.Default, TenantRunLimits.Resolve(RuntimeLimits.Default, null, Agent()));
    }

    [Fact]
    public void AnAgentNeverGoesAboveTheOrganization()
    {
        var tenant = new TenantRunLimits { MaxRunSeconds = 60, MaxRunCostUsd = 2m, MaxToolCalls = 4, MaxDelegationDepth = 1, MaxToolSeconds = 20 };
        var agent = Agent() with { MaxRunSeconds = 90, MaxRunCostUsd = 9m, MaxToolCalls = 40, MaxDelegationDepth = 5, MaxToolSeconds = 100 };

        var limits = TenantRunLimits.Resolve(RuntimeLimits.Default, tenant, agent);

        Assert.Equal(TimeSpan.FromSeconds(60), limits.MaxExecutionDuration);
        Assert.Equal(2m, limits.MaxRunCostUsd);
        Assert.Equal(4, limits.MaxToolCalls);
        Assert.Equal(1, limits.MaxDelegationDepth);
        Assert.Equal(TimeSpan.FromSeconds(20), limits.MaxIndividualToolDuration);
        Assert.Equal(TimeSpan.FromSeconds(20), limits.ToolDurationCeiling);
        Assert.Equal(9m, TenantRunLimits.Resolve(RuntimeLimits.Default, null, agent).MaxRunCostUsd);
    }

    [Fact]
    public void SavingAValueAboveTheOrganizationIsRefused()
    {
        var tenant = new TenantRunLimits { MaxRunCostUsd = 2m, MaxToolCalls = 4, MaxToolSeconds = 20 };

        Assert.Null(tenant.RefuseAbove(4, 900, 2m, 9, 20));
        Assert.Contains("2 US dollars", tenant.RefuseAbove(null, null, 2.5m, null, null));
        Assert.NotNull(tenant.RefuseAbove(5, null, null, null, null));
        Assert.NotNull(tenant.RefuseAbove(null, null, null, null, 21));
        Assert.NotNull(tenant.RefuseAbove(new AgentToolLimit { ToolName = "a", TimeoutSeconds = 21 }));
        Assert.NotNull(tenant.RefuseAbove(new AgentToolLimit { ToolName = "a", MaxCalls = 5 }));
        Assert.Null(tenant.RefuseAbove(new AgentToolLimit { ToolName = "a", MaxCalls = 4, TimeoutSeconds = 20 }));
    }

    [Fact]
    public void ValuesOutOfRangeAreRefused()
    {
        Assert.Null(TenantRunLimits.Validate(null, null, null, null));
        Assert.Null(TenantRunLimits.Validate(1, 10, 0.01m, 0));
        Assert.NotNull(TenantRunLimits.Validate(0, null, null, null));
        Assert.NotNull(TenantRunLimits.Validate(null, 9, null, null));
        Assert.NotNull(TenantRunLimits.Validate(null, null, 101m, null));
        Assert.NotNull(TenantRunLimits.Validate(null, null, null, 11));
    }
}
