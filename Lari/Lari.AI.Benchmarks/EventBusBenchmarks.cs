using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;


namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
public class EventBusBenchmarks
{
    private InMemoryRunEventBus _bus = null!;
    private AgentRunEvent _event = null!;

    [GlobalSetup]
    public void Setup()
    {
        _bus = new InMemoryRunEventBus(TimeSpan.FromMinutes(30));
        _event = new AgentRunEvent(AgentRunEventType.RunCompleted, "done", DateTimeOffset.UtcNow)
        {
            RunId = AgentRunId.Create(),
            TenantId = "tenant-1"
        };
    }

    [Benchmark(Baseline = true)]
    public async Task Publish_SingleSubscriber()
    {
        var runId = _event.RunId;
        var subscriber = _bus.SubscribeAsync(runId).GetAsyncEnumerator();
        await _bus.PublishAsync(_event);
        while (await subscriber.MoveNextAsync())
        {
            if (subscriber.Current.Type == AgentRunEventType.RunCompleted)
                break;
        }
        await subscriber.DisposeAsync();
    }

    [Benchmark]
    public async Task Publish_FanOut10()
    {
        var runId = _event.RunId;
        var subscribers = new IAsyncEnumerator<AgentRunEvent>[10];
        for (var i = 0; i < subscribers.Length; i++)
            subscribers[i] = _bus.SubscribeAsync(runId).GetAsyncEnumerator();

        await _bus.PublishAsync(_event);

        foreach (var s in subscribers)
        {
            while (await s.MoveNextAsync())
            {
                if (s.Current.Type == AgentRunEventType.RunCompleted)
                    break;
            }
            await s.DisposeAsync();
        }
    }

    [Benchmark]
    public async Task Publish_FanOut100()
    {
        var runId = _event.RunId;
        var subscribers = new IAsyncEnumerator<AgentRunEvent>[100];
        for (var i = 0; i < subscribers.Length; i++)
            subscribers[i] = _bus.SubscribeAsync(runId).GetAsyncEnumerator();

        await _bus.PublishAsync(_event);

        foreach (var s in subscribers)
        {
            while (await s.MoveNextAsync())
            {
                if (s.Current.Type == AgentRunEventType.RunCompleted)
                    break;
            }
            await s.DisposeAsync();
        }
    }
}
