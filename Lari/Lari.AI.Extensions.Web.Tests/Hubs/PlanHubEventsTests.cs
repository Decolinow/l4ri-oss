using Lari.AI.Api.Hubs;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Runtime.Plans.InMemory;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Hubs;

/// <summary><c>PlanUpdated</c> goes to the owner of the plan and to nobody for a plan of another tenant.</summary>
public sealed class PlanHubEventsTests
{
    [Fact]
    public async Task TheOwnerIsToldWhichTasksChanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryWorkPlanStore();
        var plan = await store.CreateAsync(new WorkPlan(WorkPlan.NewId(), "t1", "owner", "Title", "Goal", Guid.NewGuid(), DateTimeOffset.UtcNow), ct);
        object?[]? sent = null;
        var client = new Mock<IClientProxy>();
        client.Setup(c => c.SendCoreAsync(PlanHubEvents.PlanUpdated, It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((_, args, _) => sent = args)
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.User("owner")).Returns(client.Object);
        var hub = new Mock<IHubContext<AgentRunHub>>();
        hub.SetupGet(h => h.Clients).Returns(clients.Object);
        var notifier = new HubPlanUpdateNotifier(hub.Object, store);

        await notifier.PlanUpdatedAsync("t2", plan.Id, 2, ["t1"], ct);
        Assert.Null(sent);

        await notifier.PlanUpdatedAsync("t1", plan.Id, 2, ["t1"], ct);
        var wire = Assert.IsType<PlanUpdatedWire>(Assert.Single(sent!));
        Assert.Equal((plan.Id, 2L), (wire.PlanId, wire.Version));
        Assert.Equal(["t1"], wire.ChangedTaskIds);
    }
}
