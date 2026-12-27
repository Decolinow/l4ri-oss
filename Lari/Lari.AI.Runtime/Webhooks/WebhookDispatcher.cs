using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Webhooks;
using Lari.AI.Runtime.Security;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Webhooks;

/// <summary>
/// Makes one attempt to send a delivery: signs the body with the secret of the subscription, posts it through the outbound client that
/// refuses internal addresses and does not follow redirects, logs the attempt and decides, by the retry policy, whether the delivery is
/// done, waits for a retry or has failed for good.
/// </summary>
public sealed class WebhookDispatcher
{
    private readonly IWebhookStore _store;
    private readonly ISecretEncryptionService _encryption;
    private readonly OutboundHttpClients _clients;
    private readonly WebhookOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<WebhookDispatcher>? _logger;
    private readonly Func<double> _jitter;

    /// <summary>Creates the dispatcher; <paramref name="jitter"/> returns a number from 0 to 1 (random by default).</summary>
    public WebhookDispatcher(
        IWebhookStore store,
        ISecretEncryptionService encryption,
        OutboundHttpClients clients,
        WebhookOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger<WebhookDispatcher>? logger = null,
        Func<double>? jitter = null)
    {
        _store = store;
        _encryption = encryption;
        _clients = clients;
        _options = options ?? new WebhookOptions();
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _jitter = jitter ?? Random.Shared.NextDouble;
    }

    /// <summary>Sends the delivery once and stores the result; returns the stored delivery.</summary>
    public async ValueTask<WebhookDelivery> AttemptAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var subscription = await _store.GetSubscriptionAsync(delivery.TenantId, delivery.SubscriptionId, cancellationToken);
        var startedAt = _time.GetUtcNow();
        var number = delivery.AttemptsMade + 1;
        if (subscription is null || !subscription.Enabled)
        {
            return await FinishAsync(delivery, new WebhookAttempt(number, startedAt, null, "The subscription is disabled or was removed.", 0), retryable: false, cancellationToken);
        }

        int? statusCode = null;
        string? error = null;
        var retryable = true;
        var watch = Stopwatch.StartNew();
        try
        {
            var secret = _encryption.Decrypt(subscription.EncryptedSecret, subscription.SecretIv);
            using var request = Build(subscription, delivery, secret, startedAt);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.RequestTimeout);
            using var response = await _clients.ModelSupplied.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            statusCode = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                watch.Stop();
                return await FinishAsync(delivery, new WebhookAttempt(number, startedAt, statusCode, null, watch.ElapsedMilliseconds), true, cancellationToken);
            }

            error = $"The receiver answered {statusCode}.";
            retryable = WebhookRetryPolicy.IsRetryable(statusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            error = "The receiver did not answer in time.";
        }
        catch (HttpRequestException exception) when (IsBlockedAddress(exception))
        {
            error = "The address resolves to a network address that outbound calls may not reach.";
            retryable = false;
        }
        catch (HttpRequestException)
        {
            error = "The receiver could not be reached.";
        }
        catch (Exception exception)
        {
            // A broken secret or request is not a receiver problem and not worth retrying; the text names no value.
            _logger?.LogWarning(exception, "Webhook delivery {DeliveryId} could not be prepared", delivery.Id);
            error = "The delivery could not be prepared.";
            retryable = false;
        }

        watch.Stop();
        return await FinishAsync(delivery, new WebhookAttempt(number, startedAt, statusCode, error, watch.ElapsedMilliseconds), retryable, cancellationToken);
    }

    // The connect callback of the outbound client refuses the address; the handler wraps that error, so the whole chain is read.
    private static bool IsBlockedAddress(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("disallowed network address", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private HttpRequestMessage Build(WebhookSubscription subscription, WebhookDelivery delivery, string secret, DateTimeOffset at)
    {
        var timestamp = at.ToUnixTimeSeconds();
        var request = new HttpRequestMessage(HttpMethod.Post, subscription.Url)
        {
            Content = new StringContent(delivery.Payload, Encoding.UTF8, new MediaTypeHeaderValue("application/json"))
        };
        request.Headers.UserAgent.ParseAdd("Lari-Webhooks/1");
        request.Headers.TryAddWithoutValidation(WebhookSigner.IdHeader, delivery.EventId);
        request.Headers.TryAddWithoutValidation(WebhookSigner.DeliveryHeader, delivery.Id.ToString());
        request.Headers.TryAddWithoutValidation(WebhookSigner.EventHeader, delivery.EventType);
        request.Headers.TryAddWithoutValidation(WebhookSigner.TimestampHeader, timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation(WebhookSigner.SignatureHeader, WebhookSigner.Sign(secret, timestamp, delivery.Payload));
        return request;
    }

    private async ValueTask<WebhookDelivery> FinishAsync(WebhookDelivery delivery, WebhookAttempt attempt, bool retryable, CancellationToken cancellationToken)
    {
        var log = delivery.Attempts.Append(attempt).TakeLast(_options.MaxLoggedAttempts).ToList();
        var now = _time.GetUtcNow();
        WebhookDelivery updated;
        if (attempt.Error is null)
        {
            updated = delivery with { Status = WebhookDeliveryStatus.Succeeded, Attempts = log, LeasedUntil = null };
        }
        else
        {
            var delay = retryable ? _options.RetryPolicy.NextDelay(attempt.Number, _jitter()) : null;
            updated = delay is { } wait
                ? delivery with { Status = WebhookDeliveryStatus.Pending, Attempts = log, NextAttemptAt = now + wait, LeasedUntil = null }
                : delivery with { Status = WebhookDeliveryStatus.Failed, Attempts = log, LeasedUntil = null };
        }

        await _store.UpdateDeliveryAsync(updated, cancellationToken);
        return updated;
    }
}
