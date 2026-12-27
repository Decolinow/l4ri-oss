using Lari.AI.Api.Hubs;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

/// <summary>
/// When the live stream of a run was cut or dropped events, the bus says so and the hub reloads what is missing from the durable
/// event store, without comparing sequence numbers and without sending an event twice.
/// </summary>
public class AgentRunHubReloadTests
{
    private const string Tenant = "tenant-1";
    private const string User = "user-1";

    private sealed class ScriptedBus(params Func<long?, IAsyncEnumerable<AgentRunEvent>>[] subscriptions) : IRunEventBus
    {
        private int _next;

        public List<long?> SubscribedAfter { get; } = [];

        public ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(AgentRunId runId, long? afterSequence = null, CancellationToken cancellationToken = default)
        {
            SubscribedAfter.Add(afterSequence);
            return subscriptions[Math.Min(_next++, subscriptions.Length - 1)](afterSequence);
        }

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default) => ValueTask.FromResult(0L);
    }

    private static async IAsyncEnumerable<AgentRunEvent> Yield(
        IEnumerable<AgentRunEvent> events,
        Exception? thenThrow = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var evt in events)
        {
            await Task.Yield();
            yield return evt;
        }

        if (thenThrow is not null)
        {
            throw thenThrow;
        }
    }

    private static AgentRunEvent Event(AgentRunId run, long sequence, AgentRunEventType type = AgentRunEventType.OutputDeltaProduced)
        => new(type, $"m{sequence}", DateTimeOffset.UtcNow) { RunId = run, TenantId = Tenant, Sequence = sequence };

    private static async Task<(AgentRunHub Hub, List<AgentRunEvent> Received, InMemoryAgentRunEventStore Store)> CreateAsync(ScriptedBus bus, AgentRunId run)
    {
        var runs = new InMemoryRunStore();
        var store = new InMemoryAgentRunEventStore();
        await runs.CreateAsync(new AgentRun(run, new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Running, "in", Tenant, DateTimeOffset.UtcNow)
        {
            UserId = User
        }, TestContext.Current.CancellationToken);

        var received = new List<AgentRunEvent>();
        var claims = new[] { new Claim(LariClaimTypes.TenantId, Tenant), new Claim(ClaimTypes.NameIdentifier, User) };
        var context = new Mock<HubCallerContext>();
        context.Setup(c => c.ConnectionId).Returns("connection-1");
        context.Setup(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")));
        context.Setup(c => c.ConnectionAborted).Returns(CancellationToken.None);
        var caller = new Mock<ISingleClientProxy>();
        caller.Setup(p => p.SendCoreAsync("OnEvent", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback((string _, object?[] args, CancellationToken _) =>
            {
                lock (received) received.Add((AgentRunEvent)args[0]!);
            })
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubCallerClients>();
        clients.Setup(c => c.Caller).Returns(caller.Object);

        var hub = new AgentRunHub(Mock.Of<IAgentRuntime>(), Mock.Of<IAgentRunOrchestrator>(), bus, store, runs, NullLogger<AgentRunHub>.Instance)
        {
            Context = context.Object,
            Clients = clients.Object,
            Groups = Mock.Of<IGroupManager>()
        };
        return (hub, received, store);
    }

    [Fact]
    public async Task AReloadSignal_SendsWhatTheStoreHasThatTheLiveStreamLost_ExactlyOnce()
    {
        var run = AgentRunId.Create();
        var stored = Enumerable.Range(1, 5).Select(i => Event(run, i)).ToList();
        InMemoryAgentRunEventStore? eventStore = null;

        // The store has 1 and 2 when the hub subscribes. The live tail then lost 3 and 4: the observer writes 3 to 5 to the store and
        // the bus signals that 4 may be missing. Event 5 is both in the store (sent by the reload) and still in the tail; 6 is only live.
        async IAsyncEnumerable<AgentRunEvent> Live([EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var evt in stored.Skip(2))
            {
                await eventStore!.AppendAsync(evt, ct);
            }

            yield return Event(run, 4, AgentRunEventType.HistoryReloadRequired);
            yield return stored[4];
            yield return Event(run, 6, AgentRunEventType.RunCompleted);
        }

        var bus = new ScriptedBus(_ => Live());
        var (hub, received, store) = await CreateAsync(bus, run);
        eventStore = store;
        foreach (var evt in stored.Take(2))
        {
            await store.AppendAsync(evt, TestContext.Current.CancellationToken);
        }

        await hub.SubscribeRun(run.Value, afterSequence: 0).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], received.Select(e => e.Sequence));
        Assert.DoesNotContain(received, e => e.Type == AgentRunEventType.HistoryReloadRequired);
    }

    [Fact]
    public async Task ASubscriberTheBusStoppedHoldingEventsFor_ReloadsFromTheStoreAndSubscribesAgainFromThere()
    {
        var run = AgentRunId.Create();
        var bus = new ScriptedBus(
            _ => Yield([], thenThrow: new RunEventSubscriberFellBehindException(run, 10)),
            _ => Yield([Event(run, 7, AgentRunEventType.RunCompleted)]));
        var (hub, received, store) = await CreateAsync(bus, run);
        foreach (var sequence in Enumerable.Range(1, 6))
        {
            await store.AppendAsync(Event(run, sequence), TestContext.Current.CancellationToken);
        }

        await hub.SubscribeRun(run.Value, afterSequence: 2).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal(6L, bus.SubscribedAfter[1]);
        Assert.Equal([3L, 4L, 5L, 6L, 7L], received.Select(e => e.Sequence));
        Assert.Equal(received.Select(e => e.EventId).Distinct().Count(), received.Count);
    }
}
