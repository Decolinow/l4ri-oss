using System.Globalization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.Monitoring;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Identity;

/// <summary>
/// Listens to the access cache's invalidation channel and tells the backend (and through it every in-process cache of this replica) what
/// another replica invalidated. The announcement is an accelerator, never the authority: while this service is not connected the backend
/// reports an unhealthy feed, which makes the in-process layer be bypassed, and on every (re)connection the backend announces "every tenant"
/// so whatever was cached while messages could be lost is dropped. The connection is opened here, off the host's start (a Redis that is down
/// never blocks or fails the start) and retried until the host stops.
/// </summary>
public sealed class RedisAccessInvalidationSubscriber : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HealthPoll = TimeSpan.FromSeconds(1);

    private readonly RedisAccessCacheBackend _backend;
    private readonly ILogger<RedisAccessInvalidationSubscriber>? _logger;

    /// <summary>Creates the subscriber.</summary>
    /// <param name="backend">The backend whose feed health and invalidation notices this service drives.</param>
    /// <param name="logger">Receives status messages; no logging when <see langword="null"/>.</param>
    public RedisAccessInvalidationSubscriber(RedisAccessCacheBackend backend, ILogger<RedisAccessInvalidationSubscriber>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backend = backend;
        _logger = logger;
    }

    /// <summary>Subscribes to the invalidation channel and keeps the connection and the backend's feed health up to date (polled every second) until the host stops. A failed attempt is counted and retried after two seconds.</summary>
    /// <param name="stoppingToken">Signals that the host is stopping.</param>
    /// <returns>A task that completes when the host stops.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var connection = await _backend.ConnectionAsync().AsTask().WaitAsync(stoppingToken);
                var subscriber = connection.GetSubscriber();
                var channel = RedisChannel.Literal(RedisAccessCacheBackend.Channel);
                var queue = await subscriber.SubscribeAsync(channel);
                queue.OnMessage(message => Handle(message.Message));

                // Messages sent before this point may have been missed: drop everything cached so far, then trust the feed.
                _backend.RaiseInvalidated(new AccessInvalidationNotice(null, 0));
                _backend.SetFeedHealthy(true);
                _logger?.LogInformation("The access cache invalidation feed is connected.");

                var wasHealthy = true;
                while (!stoppingToken.IsCancellationRequested)
                {
                    await Task.Delay(HealthPoll, stoppingToken);
                    var healthy = connection.IsConnected && subscriber.IsConnected(channel);
                    if (healthy == wasHealthy)
                    {
                        continue;
                    }

                    _backend.SetFeedHealthy(healthy);
                    if (healthy)
                    {
                        _backend.RaiseInvalidated(new AccessInvalidationNotice(null, 0));
                        _logger?.LogInformation("The access cache invalidation feed reconnected.");
                    }
                    else
                    {
                        _logger?.LogWarning("The access cache invalidation feed is down; the in-process access cache is bypassed until it returns.");
                    }

                    wasHealthy = healthy;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is RedisException or TimeoutException or InvalidOperationException or IOException)
            {
                _backend.SetFeedHealthy(false);
                RedisDiagnostics.AccessCacheSubscribeFailures.Add(1);
                _logger?.LogWarning(exception, "The access cache invalidation feed could not subscribe; retrying.");
                try
                {
                    await Task.Delay(RetryDelay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        _backend.SetFeedHealthy(false);
    }

    private void Handle(RedisValue payload) => _backend.RaiseInvalidated(ParseMessage((string?)payload));

    /// <summary>"{tenant}:{epoch}", the tenant percent-encoded (no colon can occur in it). A message nobody can read means "something changed everywhere".</summary>
    internal static AccessInvalidationNotice ParseMessage(string? text)
    {
        var colon = text?.LastIndexOf(':') ?? -1;
        if (text is null || colon <= 0 || !long.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var epoch))
        {
            return new AccessInvalidationNotice(null, 0);
        }

        return new AccessInvalidationNotice(RedisAccessCacheBackend.DecodeSegment(text[..colon]), epoch);
    }
}
