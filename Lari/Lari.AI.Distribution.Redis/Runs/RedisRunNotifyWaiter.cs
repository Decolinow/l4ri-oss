using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Runs;

/// <summary>
/// Wakes a reader when something was published, instead of polling on a timer: the bus <c>PUBLISH</c>es a message on a channel
/// from the same script that appends the event, and this waiter turns the message into a released semaphore. The wait always has a
/// timeout (the fallback poll), so a lost notification costs at most that long. Poll load is proportional to events, not to
/// subscribers.
/// </summary>
internal sealed class RedisRunNotifyWaiter : IAsyncDisposable
{
    private readonly ISubscriber _subscriber;
    private readonly RedisChannel _channel;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Action<RedisChannel, RedisValue> _handler;

    private RedisRunNotifyWaiter(ISubscriber subscriber, RedisChannel channel)
    {
        _subscriber = subscriber;
        _channel = channel;
        _handler = (_, _) =>
        {
            try
            {
                _signal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled: one wake-up covers every message published before the reader looks.
            }
        };
    }

    /// <summary>Subscribes to <paramref name="channelName"/>.</summary>
    public static async Task<RedisRunNotifyWaiter> CreateAsync(IConnectionMultiplexer redis, string channelName)
    {
        var waiter = new RedisRunNotifyWaiter(redis.GetSubscriber(), RedisChannel.Literal(channelName));
        await waiter._subscriber.SubscribeAsync(waiter._channel, waiter._handler).ConfigureAwait(false);
        return waiter;
    }

    /// <summary>Forgets notifications that arrived before now; call it before reading, so one that arrives after is kept.</summary>
    public void Drain()
    {
        while (_signal.Wait(0))
        {
        }
    }

    /// <summary>Waits for a notification or <paramref name="fallback"/>, whichever comes first.</summary>
    public async Task WaitAsync(TimeSpan fallback, CancellationToken cancellationToken)
        => await _signal.WaitAsync(fallback, cancellationToken).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _subscriber.UnsubscribeAsync(_channel, _handler).ConfigureAwait(false);
        }
        catch (RedisException)
        {
            // The connection is gone anyway; the subscription goes with it.
        }

        _signal.Dispose();
    }
}
