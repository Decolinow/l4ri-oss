using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Hosted background worker that drains the webhook inbox and dispatches the
/// outbox on a polling interval. Responses are aggregated by the worker —
/// never streamed to the channel per token.
/// </summary>
public sealed class WhatsAppChannelWorkerService(
    WhatsAppInboxWorker inboxWorker,
    WhatsAppOutboxDispatcher outboxDispatcher,
    IOptions<WhatsAppOptions> options,
    ILogger<WhatsAppChannelWorkerService> logger) : BackgroundService
{
    private readonly WhatsAppInboxWorker _inboxWorker = inboxWorker;
    private readonly WhatsAppOutboxDispatcher _outboxDispatcher = outboxDispatcher;
    private readonly WhatsAppOptions _options = options.Value;
    private readonly ILogger<WhatsAppChannelWorkerService> _logger = logger;

    /// <summary>
    /// Loops until stopped: one inbox batch, one outbox dispatch, then waits <c>WorkerPollingInterval</c>.
    /// An exception in a cycle (other than shutdown cancellation) is logged as a warning and the loop continues.
    /// </summary>
    /// <param name="stoppingToken">Signalled when the host is shutting down.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _inboxWorker.ProcessInboxAsync(_options.InboxBatchSize, stoppingToken);
                await _outboxDispatcher.DispatchDueAsync(_options.OutboxBatchSize, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "WhatsApp worker cycle failed; will retry on the next polling interval.");
            }

            try
            {
                await Task.Delay(_options.WorkerPollingInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
