using Lari.AI.Api.Hubs;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Security.Claims;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

/// <summary>
/// Subscribing to a nested delegated run by its own id replays and follows the root stream, filtered to the
/// events of that run, in one sequence space.
/// </summary>
public class AgentRunHubSubscribeTests
{
    private const string Tenant = "tenant-1";
    private const string User = "user-1";

    private sealed class Fixture
    {
        public InMemoryRunStore Runs { get; } = new();
        public InMemoryAgentRunEventStore Store { get; } = new();
        public InMemoryRunEventBus Bus { get; } = new();
        public AgentRunId Root { get; } = new(Guid.NewGuid());
        public AgentRunId Child { get; } = new(Guid.NewGuid());
        public AgentRunId Sibling { get; } = new(Guid.NewGuid());
        public List<AgentRunEvent> Received { get; } = [];
        private long _sequence;

        public async Task InitializeAsync()
        {
            await Create(Root, null, AgentRunState.Running);
            await Create(Child, Root, AgentRunState.Running);
            await Create(Sibling, Root, AgentRunState.Running);
        }

        private async Task Create(AgentRunId id, AgentRunId? root, AgentRunState state)
            => await Runs.CreateAsync(new AgentRun(id, new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), state, "in", Tenant, DateTimeOffset.UtcNow)
            {
                UserId = User,
                RootRunId = root,
                ParentRunId = root
            }, TestContext.Current.CancellationToken);

        /// <summary>Appends one root-stream event (store and bus, as the runtime does), projected from <paramref name="source"/> when given.</summary>
        public async Task<AgentRunEvent> Publish(AgentRunEventType type, AgentRunId? source = null, string message = "m")
        {
            var evt = new AgentRunEvent(type, message, DateTimeOffset.UtcNow)
            {
                RunId = Root,
                SourceRunId = source,
                TenantId = Tenant,
                Sequence = ++_sequence
            };
            await Store.AppendAsync(evt, TestContext.Current.CancellationToken);
            await Bus.PublishAsync(evt, TestContext.Current.CancellationToken);
            return evt;
        }

        public CancellationToken ConnectionAborted { get; set; }

        public AgentRunHub CreateHub()
        {
            var claims = new[] { new Claim(LariClaimTypes.TenantId, Tenant), new Claim(ClaimTypes.NameIdentifier, User) };
            var context = new Mock<HubCallerContext>();
            context.Setup(c => c.ConnectionId).Returns("connection-1");
            context.Setup(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")));
            context.Setup(c => c.ConnectionAborted).Returns(ConnectionAborted);

            var caller = new Mock<ISingleClientProxy>();
            caller.Setup(p => p.SendCoreAsync("OnEvent", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Callback((string _, object?[] args, CancellationToken _) =>
                {
                    lock (Received) Received.Add((AgentRunEvent)args[0]!);
                })
                .Returns(Task.CompletedTask);
            var clients = new Mock<IHubCallerClients>();
            clients.Setup(c => c.Caller).Returns(caller.Object);

            return new AgentRunHub(
                Mock.Of<IAgentRuntime>(), Mock.Of<IAgentRunOrchestrator>(), Bus, Store, Runs, NullLogger<AgentRunHub>.Instance)
            {
                Context = context.Object,
                Clients = clients.Object,
                Groups = Mock.Of<IGroupManager>()
            };
        }

        public IReadOnlyList<long> ReceivedSequences()
        {
            lock (Received) return Received.Select(e => e.Sequence).ToArray();
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the hub.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task NestedRunSubscription_ReplaysAndFollowsOnlyThatRunsEventsWithoutDuplicates()
    {
        var f = new Fixture();
        await f.InitializeAsync();
        await f.Publish(AgentRunEventType.RunStarted);                         // 1 root own
        await f.Publish(AgentRunEventType.ToolCallStarted, f.Child);          // 2 child
        await f.Publish(AgentRunEventType.ToolCallStarted, f.Sibling);        // 3 sibling
        await f.Publish(AgentRunEventType.ToolCallCompleted);                  // 4 root own

        var subscription = f.CreateHub().SubscribeRun(f.Child.Value);
        await WaitUntil(() => f.ReceivedSequences().Count == 1);
        Assert.False(subscription.IsCompleted);

        await f.Publish(AgentRunEventType.OutputDeltaProduced, f.Child, "a");  // 5 child
        await f.Publish(AgentRunEventType.OutputDeltaProduced, f.Sibling);    // 6 sibling
        await f.Publish(AgentRunEventType.OutputDeltaProduced, f.Child, "b");  // 7 child
        await WaitUntil(() => f.ReceivedSequences().Count == 3);

        // The child finishes; its terminal event is never projected, the parent's next event ends the subscription.
        await f.Runs.UpdateStateAsync(f.Child, AgentRunState.Completed, TestContext.Current.CancellationToken);
        await f.Publish(AgentRunEventType.ToolCallCompleted);                  // 8 root own
        await subscription.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal([2L, 5L, 7L], f.ReceivedSequences());
        Assert.All(f.Received, e => Assert.Equal(f.Child, e.SourceRunId));
    }

    [Fact]
    public async Task NestedRunSubscription_ByATerminalRun_ReturnsAfterTheReplay()
    {
        var f = new Fixture();
        await f.InitializeAsync();
        await f.Publish(AgentRunEventType.ToolCallStarted, f.Child);
        await f.Publish(AgentRunEventType.ToolCallStarted, f.Sibling);
        await f.Runs.UpdateStateAsync(f.Child, AgentRunState.Completed, TestContext.Current.CancellationToken);

        await f.CreateHub().SubscribeRun(f.Child.Value).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal([1L], f.ReceivedSequences());
    }

    [Fact]
    public async Task NestedRunSubscription_HonorsAfterSequenceOfTheRootStream()
    {
        var f = new Fixture();
        await f.InitializeAsync();
        await f.Publish(AgentRunEventType.ToolCallStarted, f.Child);   // 1
        await f.Publish(AgentRunEventType.ToolCallStarted, f.Child);   // 2
        await f.Publish(AgentRunEventType.ToolCallStarted, f.Child);   // 3
        await f.Runs.UpdateStateAsync(f.Child, AgentRunState.Completed, TestContext.Current.CancellationToken);

        await f.CreateHub().SubscribeRun(f.Child.Value, afterSequence: 1).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal([2L, 3L], f.ReceivedSequences());
    }

    [Fact]
    public async Task RootSubscription_StillReceivesTheRootsOwnAndProjectedChildEventsUntilTheTerminalEvent()
    {
        var f = new Fixture();
        await f.InitializeAsync();
        await f.Publish(AgentRunEventType.RunStarted);                     // 1
        await f.Publish(AgentRunEventType.ToolCallStarted, f.Child);       // 2

        var subscription = f.CreateHub().SubscribeRun(f.Root.Value);
        await WaitUntil(() => f.ReceivedSequences().Count == 2);

        await f.Publish(AgentRunEventType.OutputDeltaProduced, f.Sibling); // 3
        await f.Publish(AgentRunEventType.RunCompleted);                   // 4 root terminal
        await subscription.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal([1L, 2L, 3L, 4L], f.ReceivedSequences());
    }

    [Fact]
    public async Task ASubscriberThatDisconnects_EndsTheSubscriptionWithoutAnError()
    {
        var f = new Fixture();
        await f.InitializeAsync();
        await f.Publish(AgentRunEventType.RunStarted);
        using var connection = new CancellationTokenSource();

        f.ConnectionAborted = connection.Token;

        var subscription = f.CreateHub().SubscribeRun(f.Root.Value);
        await WaitUntil(() => f.ReceivedSequences().Count == 1);
        await connection.CancelAsync();

        // SignalR logs a hub method that throws at error level; a client that left is not an error.
        await subscription.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
