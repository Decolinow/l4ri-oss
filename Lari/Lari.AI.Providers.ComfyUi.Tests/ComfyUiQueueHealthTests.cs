using System.Net;
using Lari.AI.Core.Generation.Ports;
using Xunit;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiQueueHealthTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheHealthCountsRunningAndPendingJobsWithoutQueuingAnything()
    {
        var server = new FakeComfyServer
        {
            QueueFor = _ => "{\"queue_running\":[[1,\"a\",{},{},[]]],\"queue_pending\":[[2,\"b\",{},{},[]],[3,\"c\",{},{},[]]]}"
        };

        var health = await ((IGenerationQueueStatus)server.Client()).GetQueueHealthAsync(Ct);

        Assert.Equal((true, 1, 2, (string?)null), (health.Reachable, health.Running, health.Pending, health.Error));
        Assert.True(health.AcceptsJobs);
        Assert.Empty(server.Posts("/prompt"));
    }

    [Fact]
    public async Task AFullQueueIsReachableButAcceptsNoJob()
    {
        var server = new FakeComfyServer();
        var depth = (await server.Client().GetQueueHealthAsync(Ct)).MaxDepth;
        server.QueueFor = _ => "{\"queue_running\":[],\"queue_pending\":["
            + string.Join(",", Enumerable.Range(0, depth).Select(index => $"[{index},\"j{index}\",{{}},{{}},[]]")) + "]}";

        var health = await server.Client().GetQueueHealthAsync(Ct);

        Assert.True(health.Reachable);
        Assert.False(health.AcceptsJobs);
    }

    [Fact]
    public async Task AServerThatDoesNotAnswerIsReportedNotThrown()
    {
        var server = new FakeComfyServer { Override = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) };

        var health = await server.Client().GetQueueHealthAsync(Ct);

        Assert.False(health.Reachable);
        Assert.False(health.AcceptsJobs);
        Assert.Equal("Unavailable", health.Error);
    }
}
