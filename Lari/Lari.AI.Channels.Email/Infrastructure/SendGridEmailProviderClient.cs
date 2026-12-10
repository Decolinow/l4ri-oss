using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Email.Configuration;
using Lari.AI.Channels.Email.Domain;
using Lari.AI.Channels.Email.Ports;
using Lari.AI.Core.Shared.Http;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Email.Infrastructure;

/// <summary>
/// SendGrid's official v3 Mail Send API adapter. The idempotency key is sent
/// as a provider request header; the consuming application owns any broader
/// idempotency and approval policy.
/// </summary>
public sealed class SendGridEmailProviderClient(
    HttpClient httpClient,
    IOptions<EmailOptions> options) : IEmailProviderClient
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly EmailOptions _options = options.Value;

    /// <summary>Sends the email with <c>POST /v3/mail/send</c> as a plain-text single-recipient message.</summary>
    /// <remarks>
    /// Failures are returned, not thrown: <c>provider_not_supported</c> (provider option is not sendgrid) and <c>provider_not_configured</c> (no API key or from address) before any request; a non-success status is a failure coded by the
    /// status number with sanitized response text and is not retryable. A timeout or a connection failure after the request may have been sent is <c>email_outcome_unknown</c> (not retryable); only a failure that provably never left is a retryable
    /// <c>transport_error</c>. On success the id is the <c>X-Message-Id</c> response header, or <see langword="null"/> (unknown) when the header is absent or blank; the idempotency key is never reported as the provider id. The idempotency key is sent as <c>X-Idempotency-Key</c>.
    /// </remarks>
    /// <param name="message">The email to send.</param>
    /// <param name="idempotencyKey">Key that is unique per intended email.</param>
    /// <param name="cancellationToken">Token to cancel the send.</param>
    /// <returns>A success result with the provider message id (<see langword="null"/> when SendGrid sent none), or a classified failure.</returns>
    public async Task<OutboundSendResult> SendAsync(
        EmailProviderMessage message,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(_options.Provider, "sendgrid", StringComparison.OrdinalIgnoreCase))
        {
            return OutboundSendResult.Failure(
                "provider_not_supported",
                $"Email provider '{_options.Provider}' is not supported by this adapter.");
        }

        if (string.IsNullOrWhiteSpace(_options.ApiKey)
            || string.IsNullOrWhiteSpace(_options.FromAddress))
        {
            return OutboundSendResult.Failure(
                "provider_not_configured",
                "The official email provider requires an API key and a verified from address.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v3/mail/send")
        {
            Content = JsonContent.Create(new
            {
                personalizations = new[]
                {
                    new { to = new[] { new { email = message.ToAddress } } }
                },
                from = new { email = message.FromAddress, name = message.FromName },
                subject = message.Subject,
                content = new[] { new { type = "text/plain", value = message.TextBody } }
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        request.Headers.TryAddWithoutValidation("X-Idempotency-Key", idempotencyKey);

        try
        {
            var response = await OutboundHttp.SendAsync(
                _httpClient, request, _options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var externalId = response.Headers.TryGetValues("X-Message-Id", out var values)
                    ? values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                    : null;
                return externalId is null
                    ? new OutboundSendResult(IsSuccess: true)
                    : OutboundSendResult.Success(externalId);
            }

            // A redirect is not followed: its status is the failure code.
            return OutboundSendResult.Failure(
                ((int)response.StatusCode).ToString(),
                OutboundHttp.SafeText(response.Body, _options.ApiKey));
        }
        catch (OutboundHttpTimeoutException)
        {
            return OutcomeUnknown();
        }
        catch (OutboundHttpResponseTooLargeException)
        {
            return OutboundSendResult.Failure(
                "response_too_large", "The email provider response exceeded the size limit.", retryable: false);
        }
        catch (HttpRequestException exception) when (!OutboundHttp.IsDefinitelyNotSent(exception))
        {
            // The request may have reached the provider and the message may have been sent.
            return OutcomeUnknown();
        }
        catch (HttpRequestException exception)
        {
            return OutboundSendResult.Failure(
                "transport_error", OutboundHttp.SafeText(exception.Message, _options.ApiKey), retryable: true);
        }
    }

    private static OutboundSendResult OutcomeUnknown() => OutboundSendResult.Failure(
        "email_outcome_unknown",
        "The email request did not complete; the message may or may not have been sent. Check with the provider before sending again.",
        retryable: false);
}
