using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lari.AI.Core.Shared.Http;
using System.Text.Json.Serialization;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.TikTok.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.TikTok.Infrastructure;

/// <summary>
/// Reads the state of a TikTok publish with <c>POST /v2/post/publish/status/fetch/</c> for reconciliation. Never throws for provider or transport problems; an unreadable or unavailable answer is an <c>Unknown</c> snapshot.
/// </summary>
/// <param name="httpClient">Client pointed at the Content Posting API base address.</param>
/// <param name="options">Source of the host access token and the request timeout.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token.</param>
public sealed class TikTokPublishingStatusAdapter(
    HttpClient httpClient,
    IOptions<TikTokOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingStatusAdapter
{
    /// <summary>The single network <c>tiktok</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tiktok" };

    /// <summary>Fetches the status of <see cref="PublishingStatusRequest.ExternalPostId"/> (the TikTok publish id).</summary>
    /// <remarks>
    /// <c>publish_complete</c> maps to <c>Published</c>; <c>failed</c> and <c>publish_failed</c> to <c>Failed</c>; <c>expired</c> and HTTP 404 to <c>NotFound</c>; the processing states to <c>Processing</c>;
    /// anything else, a non-success status, a timeout or a transport error to <c>Unknown</c>. When the request selects a social account and no credential can be resolved the result is <c>Unknown</c> with code <c>channel_account_not_authorized</c>.
    /// </remarks>
    /// <param name="request">The post to reconcile.</param>
    /// <param name="cancellationToken">Token to cancel the lookup.</param>
    /// <returns>The observed status.</returns>
    public async Task<PublishingStatusSnapshot> GetStatusAsync(
        PublishingStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        var accessToken = options.Value.AccessToken;
        if (PlatformMetadataReader.HasAccountKey(request.PlatformMetadata))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver,
                request.TenantId,
                request.Network,
                request.PlatformMetadata,
                cancellationToken);
            if (credential is null)
            {
                return PublishingStatusSnapshot.Unknown(
                    "channel_account_not_authorized",
                    "The selected TikTok account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return PublishingStatusSnapshot.Unknown("provider_not_configured", "TikTok access token is not configured.");
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "/v2/post/publish/status/fetch/")
        {
            Content = JsonContent.Create(new { publish_id = request.ExternalPostId })
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await OutboundHttp.SendAsync(
                httpClient, httpRequest, options.Value.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "not_found", "TikTok publish id was not found.");
            }

            var body = ReadBody(response.Body);
            if (!response.IsSuccessStatusCode)
            {
                // A redirect is not followed: its status is the failure code.
                return new(PublishingRemoteStatus.Unknown, DateTimeOffset.UtcNow,
                    ((int)response.StatusCode).ToString(), OutboundHttp.SafeText(body?.Error?.Message, accessToken) is { Length: > 0 } message ? message : "TikTok status lookup failed.");
            }

            var status = body?.Data?.Status?.ToLowerInvariant();
            return status switch
            {
                "publish_complete" => new(PublishingRemoteStatus.Published, DateTimeOffset.UtcNow),
                "failed" or "publish_failed" => new(PublishingRemoteStatus.Failed, DateTimeOffset.UtcNow, "provider_failed", OutboundHttp.SafeText(body?.Data?.FailReason, accessToken)),
                "expired" => new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "expired", "TikTok publish request expired."),
                "processing_upload" or "processing_download" or "send_to_user_inbox" or "in_progress" => new(PublishingRemoteStatus.Processing, DateTimeOffset.UtcNow, "processing", "TikTok is still processing the publish request."),
                _ => PublishingStatusSnapshot.Unknown("unknown_provider_status", OutboundHttp.SafeText(body?.Data?.Status, accessToken))
            };
        }
        catch (OutboundHttpTimeoutException)
        {
            return PublishingStatusSnapshot.Unknown("request_timeout", "The TikTok status request timed out.");
        }
        catch (OutboundHttpResponseTooLargeException)
        {
            return PublishingStatusSnapshot.Unknown("response_too_large", "The TikTok status response exceeded the size limit.");
        }
        catch (HttpRequestException exception)
        {
            return PublishingStatusSnapshot.Unknown("transport_error", OutboundHttp.SafeText(exception.Message, accessToken));
        }
    }

    private static StatusResponse? ReadBody(string body)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<StatusResponse>(body);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private sealed record StatusResponse(
        [property: JsonPropertyName("data")] StatusData? Data,
        [property: JsonPropertyName("error")] StatusError? Error);

    private sealed record StatusData(
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("fail_reason")] string? FailReason);

    private sealed record StatusError(
        [property: JsonPropertyName("message")] string? Message);
}
