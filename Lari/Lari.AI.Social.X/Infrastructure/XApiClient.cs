using System.Net.Http.Json;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Application;
using Lari.AI.Social.Ports;
using Lari.AI.Social.X.Configuration;
using Lari.AI.Social.X.Ports;
using Microsoft.Extensions.Options;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.X.Infrastructure;

/// <summary>
/// Publishes a text post with <c>POST /2/tweets</c> using a bearer token. Every failure is returned as a <see cref="PublishResult"/>; the client does not throw for provider or transport problems.
/// </summary>
/// <remarks>
/// A request that may have reached X but got no usable answer (timeout, unreadable response, a connection failure after sending) is <c>outcome_unknown</c> and not retryable, because X documents no idempotency and a repeat could post twice.
/// A 5xx is not retryable for the same reason; a rate limit (429) is retryable and carries the wait from <c>Retry-After</c> or <c>x-rate-limit-reset</c>. A failure that provably never left the machine is a retryable transport error.
/// </remarks>
/// <param name="httpClient">Client pointed at the X API base address.</param>
/// <param name="options">Source of the host bearer token and the per-call timeout.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token.</param>
public sealed class XApiClient(
    HttpClient httpClient,
    IOptions<XOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IXClient
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly XOptions _options = options.Value;

    /// <summary>Publishes the caption as a text post.</summary>
    /// <remarks>
    /// Failures before any request: <c>channel_account_not_authorized</c> (selected account without credential), <c>provider_not_configured</c> (no token), <c>media_not_supported</c> (any media key) and <c>empty_caption</c>.
    /// A 2xx answer must carry a numeric post id, otherwise the result is <c>invalid_publish_response</c> (outcome unknown). The idempotency key is sent as <c>X-Lari-Idempotency-Key</c>; this client does not rely on X honouring it.
    /// </remarks>
    /// <param name="content">The content to publish; only the caption is sent.</param>
    /// <param name="idempotencyKey">Key that is unique per intended post.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>A success result with the X post id, or a classified failure.</returns>
    public async Task<PublishResult> PublishAsync(PublishableContent content, string idempotencyKey, CancellationToken cancellationToken)
    {
        var bearerToken = _options.BearerToken;
        if (PublishingAccountMetadata.TryGetSelectedAccount(content, out _))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, content.TenantId, content.Network, content.PlatformMetadata, cancellationToken);
            if (credential is null)
            {
                return PublishResult.Failure(
                    "channel_account_not_authorized",
                    "The selected X account could not provide an active publishing credential.");
            }

            bearerToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(bearerToken))
        {
            return PublishResult.Failure("provider_not_configured", "The X adapter requires a bearer token.");
        }
        if (content.MediaStorageKeys.Count > 0)
        {
            return PublishResult.Failure("media_not_supported", "X publishing requires a media-upload bridge; storage keys cannot be published directly.");
        }
        if (string.IsNullOrWhiteSpace(content.Caption))
        {
            return PublishResult.Failure("empty_caption", "An X post must contain text.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/2/tweets")
        {
            Content = JsonContent.Create(new { text = content.Caption })
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
        request.Headers.Add("X-Lari-Idempotency-Key", idempotencyKey);

        try
        {
            var response = await OutboundHttp.SendAsync(_httpClient, request, _options.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var body = System.Text.Json.JsonSerializer.Deserialize<XPostResponse>(
                    response.Body, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                return body?.Data?.Id is { } id && XPostId.IsValid(id)
                    ? PublishResult.Success(id)
                    : PublishFailures.OutcomeUnknown(
                        "invalid_publish_response",
                        "X did not return a valid post id; the post may have been published. Check the account before publishing again.");
            }

            // X documents x-rate-limit-reset (Unix seconds) and does not document Retry-After; either gives the wait.
            // A 5xx is not retryable: X documents no idempotency, so a repeat could post twice.
            var failure = PublishFailures.FromHttp(
                response.StatusCode, OutboundHttp.SafeText(response.Body, bearerToken), response.Headers);
            return failure.RetryAfter is null && failure.ErrorKind == PublishErrorKinds.RateLimited
                ? failure with { RetryAfter = PublishFailures.ReadResetEpoch(response.Headers, "x-rate-limit-reset") }
                : failure;
        }
        catch (OutboundHttpTimeoutException)
        {
            return OutcomeUnknown();
        }
        catch (System.Text.Json.JsonException)
        {
            return PublishFailures.OutcomeUnknown(
                "invalid_publish_response",
                "X returned an unreadable response; the post may have been published. Check the account before publishing again.");
        }
        catch (HttpRequestException exception) when (!OutboundHttp.IsDefinitelyNotSent(exception))
        {
            // The request may have reached X and the post may exist: publishing again could duplicate it.
            return OutcomeUnknown();
        }
        catch (HttpRequestException exception)
        {
            // The request never left, so the post was not created and a repeat is safe.
            return PublishFailures.Transport(OutboundHttp.SafeText(exception.Message, bearerToken), retryable: true);
        }
    }

    // X returns no identifier for a post it did not answer, and its API has no lookup by client reference.
    private static PublishResult OutcomeUnknown() => PublishFailures.OutcomeUnknown(
        XErrorCodes.OutcomeUnknown,
        "The X request did not complete; the post may or may not have been published. Check the account before publishing again.");

    private sealed record XPostResponse(XPostData? Data);
    private sealed record XPostData(string? Id);
}
