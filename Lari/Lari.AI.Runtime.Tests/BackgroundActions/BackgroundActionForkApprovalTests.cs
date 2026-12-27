using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.BackgroundActions;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>A background change of a run that asks before changing anything waits for a decision.</summary>
public sealed class BackgroundActionForkApprovalTests
{
    [Theory]
    [InlineData(ToolRisk.Write, true, BackgroundActionStatus.PendingApproval)]
    [InlineData(ToolRisk.Write, false, BackgroundActionStatus.Approved)]
    [InlineData(ToolRisk.ReadOnly, true, BackgroundActionStatus.Approved)]
    public async Task TheRunsRequirementAddsToTheTools(ToolRisk risk, bool runAsks, BackgroundActionStatus expected)
    {
        var h = new BackgroundHarness();
        var tool = h.AddTool("send", risk, requiresApproval: false);

        var (action, _) = await h.Service.RequestAsync(
            new BackgroundActionRequest(
                BackgroundHarness.Tenant, "owner", h.Agent.Id.Value, h.Agent.Name, Guid.NewGuid(), null, "session-1", "call-1",
                tool.Name, "{}", tool, null)
            {
                RequireApprovalForChanges = runAsks
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(expected, action.Status);
    }
}
