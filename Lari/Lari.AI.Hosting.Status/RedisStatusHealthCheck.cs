using StackExchange.Redis;

namespace Lari.AI.Hosting.Status;

/// <summary>Probe of Redis: one <c>PING</c> through the registered connection.</summary>
internal sealed class RedisStatusHealthCheck(Func<CancellationToken, Task<TimeSpan>> ping, TimeSpan? timeout = null)
    : StatusProbeCheck("Redis", timeout ?? DefaultTimeout)
{
    protected override async Task<string?> ProbeAsync(CancellationToken cancellationToken)
    {
        await ping(cancellationToken);
        return null;
    }

    /// <summary>The probe against the registered multiplexer. The connection is made here, off the calling thread, because connecting blocks.</summary>
    internal static RedisStatusHealthCheck FromMultiplexer(Func<IConnectionMultiplexer> multiplexer)
        => new(_ => Task.Run(async () => await multiplexer().GetDatabase().PingAsync()));
}
