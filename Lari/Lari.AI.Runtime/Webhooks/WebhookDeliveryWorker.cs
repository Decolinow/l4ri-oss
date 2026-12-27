using Lari.AI.Core.Webhooks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Webhooks;

/// <summary>Background service that takes the deliveries that are due and sends them. Several replicas may run it: a delivery is leased to one worker at a time.</summary>
public sealed class WebhookDeliveryWorker : BackgroundService
{
    private readonly IWebhookStore _store;
    private readonly WebhookDispatcher _dispatcher;
    private readonly WebhookOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<WebhookDeliveryWorker>? _logger;

    /// <summary>Creates the worker.</summary>
    public WebhookDeliveryWorker(
        IWebhookStore store, WebhookDispatcher dispatcher, WebhookOptions? options = null, TimeProvider? timeProvider = null, ILogger<WebhookDeliveryWorker>? logger = null)
    {
        _store = store;
        _dispatcher = dispatcher;
        _options = options ?? new WebhookOptions();
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Takes and sends the due deliveries once; returns how many were attempted.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var due = await _store.ClaimDueAsync(now, now + _options.Lease, _options.BatchSize, cancellationToken);
        await Parallel.ForEachAsync(
            due,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (delivery, token) =>
            {
                try
                {
                    await _dispatcher.AttemptAsync(delivery, token);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger?.LogWarning(exception, "Webhook delivery {DeliveryId} failed unexpectedly", delivery.Id);
                }
            });
        return due.Count;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "The webhook delivery pass failed");
            }

            try
            {
                await Task.Delay(_options.PollInterval, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
