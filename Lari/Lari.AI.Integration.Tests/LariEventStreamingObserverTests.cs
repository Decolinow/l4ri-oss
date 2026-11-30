using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Data.Streaming;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Xunit;

namespace Lari.AI.Integration.Tests;

/// <summary>
/// Regression: one failing sink call must not end routing for the events that follow it.
/// </summary>
public sealed class LariEventStreamingObserverTests
{
    [Fact]
    public async Task RouterFailure_OnOneEvent_DoesNotStopRoutingLaterEvents()
    {
        var bus = new InMemoryRunEventBus();
        var router = new RecordingRouter(failOnFirstEvent: true);
        var runId = AgentRunId.Create();
        using var observer = new LariEventStreamingObserver(bus, router);

        observer.Start(runId);
        await bus.PublishAsync(Event(runId, 1), TestContext.Current.CancellationToken);
        await bus.PublishAsync(Event(runId, 2), TestContext.Current.CancellationToken);

        await router.WaitForAsync(2, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(new long[] { 1, 2 }, router.RoutedSequences);
    }

    [Fact]
    public async Task SubscriptionFailure_ReconnectsAndRoutesSubsequentEvents()
    {
        var bus = new FailingThenLiveRunEventBus();
        var router = new RecordingRouter(failOnFirstEvent: false);
        var runId = AgentRunId.Create();
        using var observer = new LariEventStreamingObserver(bus, router);

        observer.Start();
        await bus.WaitForSubscriptionAsync(2, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await bus.PublishAsync(Event(runId, 1), TestContext.Current.CancellationToken);
        await router.WaitForAsync(1, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(new long[] { 1 }, router.RoutedSequences);
        Assert.Equal(2, bus.SubscriptionAttempts);
    }

    private static AgentRunEvent Event(AgentRunId runId, long sequence) => new(
        AgentRunEventType.OutputDeltaProduced, $"event {sequence}", DateTimeOffset.UtcNow)
    {
        RunId = runId,
        Sequence = sequence,
        TenantId = "tenant-a"
    };

    private sealed class RecordingRouter(bool failOnFirstEvent) : ILariEventRouter
    {
        private readonly List<long> _routed = [];
        private readonly object _gate = new();

        public IReadOnlyList<long> RoutedSequences
        {
            get
            {
                lock (_gate)
                {
                    return _routed.ToArray();
                }
            }
        }

        public ValueTask RouteEventAsync(AgentRunEvent @event, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _routed.Add(@event.Sequence);
                if (failOnFirstEvent && @event.Sequence == 1)
                {
                    throw new InvalidOperationException("sink unavailable");
                }
            }

            return ValueTask.CompletedTask;
        }

        public async Task WaitForAsync(int count, TimeSpan timeout, CancellationToken ct)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            while (RoutedSequences.Count < count && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(20, ct);
            }
        }
    }

    private sealed class FailingThenLiveRunEventBus : IRunEventBus
    {
        private readonly Channel<AgentRunEvent> _events = Channel.CreateUnbounded<AgentRunEvent>();
        private int _subscriptionAttempts;

        public int SubscriptionAttempts => Volatile.Read(ref _subscriptionAttempts);

        public ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _events.Writer.WriteAsync(runEvent, cancellationToken);
        }

        public async IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
            AgentRunId runId,
            long? afterSequence = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _subscriptionAttempts) == 1)
            {
                throw new InvalidOperationException("Temporary event bus outage.");
            }

            await foreach (var runEvent in _events.Reader.ReadAllAsync(cancellationToken))
            {
                yield return runEvent;
            }
        }

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(0L);

        public async Task WaitForSubscriptionAsync(int attempts, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            while (SubscriptionAttempts < attempts && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10, cancellationToken);
            }
        }
    }
}
