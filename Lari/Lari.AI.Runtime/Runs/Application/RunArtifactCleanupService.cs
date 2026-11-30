using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>How long an artifact record is kept: the file store's own retention.</summary>
public sealed record RunArtifactCleanupOptions(TimeSpan Retention);

/// <summary>
/// Removes artifact records once the file they describe has expired from the file store, so the table does not grow for ever.
/// The retention is the file store's own (<c>Runtime:Tools:UploadRetentionHours</c>).
/// </summary>
public sealed class RunArtifactCleanupService(
    RunArtifactCleanupOptions options,
    ILogger<RunArtifactCleanupService> logger,
    IRunArtifactStore? store = null) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A host without an artifact store has nothing to expire.
        if (store is null) return;
        var retention = options.Retention;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await store.RemoveCreatedBeforeAsync(DateTimeOffset.UtcNow - retention, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Run artifact record cleanup failed.");
            }

            await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
        }
    }
}
