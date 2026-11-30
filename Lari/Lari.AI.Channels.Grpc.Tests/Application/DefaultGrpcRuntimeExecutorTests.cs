using Lari.AI.Channels.Grpc.Application;
using Lari.AI.Channels.Grpc.Contracts;
using Lari.AI.Channels.Grpc.Tests.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.Application;

public sealed class DefaultGrpcRuntimeExecutorTests
{
    [Fact]
    public async Task ExecuteAsync_AlwaysAsksForTheModel()
    {
        var runtime = new FakeAgentRuntime(_ => Events());
        var executor = new DefaultGrpcRuntimeExecutor(runtime);
        var plan = new GrpcEndpointExecutionPlan(
            new AgentId(Guid.NewGuid()),
            "tool-seq:add|{}",
            "tenant-a",
            "conversation-1",
            null,
            null);

        await foreach (var _ in executor.ExecuteAsync(plan, TestContext.Current.CancellationToken))
        {
        }

        Assert.NotNull(runtime.LastRequest);
        Assert.Equal(AgentRunExecutionMode.Model, runtime.LastRequest!.ExecutionMode);
    }

    private static async IAsyncEnumerable<AgentRunEvent> Events()
    {
        await Task.Yield();
        yield return new AgentRunEvent(AgentRunEventType.RunCompleted, "done", DateTimeOffset.UtcNow);
    }
}
