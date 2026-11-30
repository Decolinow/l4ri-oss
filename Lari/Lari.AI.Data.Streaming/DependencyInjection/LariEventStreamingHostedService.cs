using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Data.Streaming;

/// <summary>
/// Connects the shared observer lifecycle to the application host lifecycle.
/// </summary>
internal sealed class LariEventStreamingHostedService(
    LariEventStreamingObserver observer,
    IOptions<StreamingOptions> options,
    ILogger<LariEventStreamingHostedService>? logger = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.Value.ObserverEnabled)
        {
            logger?.LogInformation(
                "The event streaming observer is disabled on this instance (Streaming ObserverEnabled is false); "
                + "no run events are routed to sinks here.");
            return Task.CompletedTask;
        }

        observer.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
        => observer.StopAsync(cancellationToken);
}
