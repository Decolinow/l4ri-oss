using Lari.AI.Core.Home.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Integrations.HomeAssistant;

/// <summary>Keeps the saved connections open and their health saved, at each health check interval.</summary>
public sealed class HomeAssistantHealthService(
    HomeAssistantClient client, IOptions<HomeOptions> options, ILogger<HomeAssistantHealthService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await client.RefreshAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The homes could not be checked.");
            }

            try
            {
                await Task.Delay(options.Value.HealthCheckInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
