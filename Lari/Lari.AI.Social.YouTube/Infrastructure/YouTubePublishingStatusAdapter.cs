using System.Net;
using System.Net.Http.Headers;

using System.Text.Json.Serialization;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.YouTube.Configuration;
using Microsoft.Extensions.Options;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.YouTube.Infrastructure;

/// <summary>Reads the processing state of a YouTube video with <c>GET /youtube/v3/videos?part=status</c> for reconciliation. Provider and transport problems are returned as snapshots, not thrown.</summary>
/// <param name="httpClient">Client pointed at the YouTube Data API base address.</param>
/// <param name="options">Source of the host token and the request timeout.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token.</param>
public sealed class YouTubePublishingStatusAdapter(
    HttpClient httpClient,
    IOptions<YouTubeOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingStatusAdapter
{
    /// <summary>The single network <c>youtube</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "youtube" };

    /// <summary>Reads the <c>uploadStatus</c> of the video.</summary>
    /// <remarks>
    /// <c>processed</c> maps to <c>Published</c> (with a watch URL as permalink); <c>uploaded</c> (the file is received but YouTube has not finished processing it) maps to <c>Processing</c>; <c>deleted</c> and HTTP 404 to <c>NotFound</c>; <c>failed</c> and <c>rejected</c> to <c>Failed</c>; any other upload status to <c>Processing</c>.
    /// Other HTTP statuses, timeouts, transport errors and unreadable responses are <c>Unknown</c>; an invalid video id is <c>Unknown</c> and no request is sent.
    /// </remarks>
    /// <param name="request">The post to reconcile; <c>ExternalPostId</c> is the YouTube video id.</param>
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
                    "The selected YouTube account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return PublishingStatusSnapshot.Unknown("provider_not_configured", "YouTube access token is not configured.");
        }

        if (!YouTubeVideoId.IsValid(request.ExternalPostId))
        {
            return PublishingStatusSnapshot.Unknown(YouTubeErrorCodes.InvalidVideoId, "The YouTube video id is not valid.");
        }

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/youtube/v3/videos?part=status&id={request.ExternalPostId}");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await OutboundHttp.SendAsync(httpClient, httpRequest, options.Value.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "not_found", "YouTube video was not found.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new(PublishingRemoteStatus.Unknown, DateTimeOffset.UtcNow,
                    ((int)response.StatusCode).ToString(), "YouTube status lookup failed.");
            }

            var body = System.Text.Json.JsonSerializer.Deserialize<VideoListResponse>(response.Body);
            var status = body?.Items?.FirstOrDefault()?.Status?.UploadStatus?.ToLowerInvariant();
            return status switch
            {
                "processed" => new(
                    PublishingRemoteStatus.Published,
                    DateTimeOffset.UtcNow,
                    PermalinkUrl: $"https://www.youtube.com/watch?v={request.ExternalPostId}"),
                "deleted" => new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "deleted", "YouTube video was deleted."),
                "failed" or "rejected" => new(PublishingRemoteStatus.Failed, DateTimeOffset.UtcNow, "provider_failed", "YouTube rejected video processing."),
                _ => new(PublishingRemoteStatus.Processing, DateTimeOffset.UtcNow, "processing", "YouTube is still processing the video.")
            };
        }
        catch (OutboundHttpTimeoutException)
        {
            return PublishingStatusSnapshot.Unknown("request_timeout", "The YouTube status request timed out.");
        }
        catch (HttpRequestException exception)
        {
            return PublishingStatusSnapshot.Unknown("transport_error", OutboundHttp.SafeText(exception.Message, accessToken));
        }
        catch (System.Text.Json.JsonException)
        {
            return PublishingStatusSnapshot.Unknown("invalid_provider_response", "YouTube returned an unreadable status response.");
        }
    }

    private sealed record VideoListResponse(
        [property: JsonPropertyName("items")] IReadOnlyList<VideoItem>? Items);

    private sealed record VideoItem(
        [property: JsonPropertyName("status")] VideoStatus? Status);

    private sealed record VideoStatus(
        [property: JsonPropertyName("uploadStatus")] string? UploadStatus);
}
