using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Application;
using Lari.AI.Social.Ports;
using Lari.AI.Social.YouTube.Application;
using Lari.AI.Social.YouTube.Configuration;
using Lari.AI.Social.YouTube.Ports;
using Microsoft.Extensions.Options;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.YouTube.Infrastructure;

/// <summary>
/// Video publish via the official YouTube Data API v3 resumable upload
/// protocol: <c>POST /upload/youtube/v3/videos?uploadType=resumable</c>
/// returns a session URI in the response's <c>Location</c> header, then the
/// video is streamed (not buffered) with a single <c>PUT</c> to that URI. A successful
/// call means YouTube accepted the video for processing — this client does
/// not poll for the processing/public-availability status, the same
/// "accepted, not yet confirmed live" scope <c>TikTokApiClient</c> already
/// has for its own platform.
/// </summary>
public sealed class YouTubeDataApiUploadClient(
    HttpClient httpClient,
    IOptions<YouTubeOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IYouTubeUploadClient
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly YouTubeOptions _options = options.Value;

    /// <summary>Uploads a video with the resumable protocol (open a session, then one streaming <c>PUT</c>).</summary>
    /// <remarks>
    /// Metadata: <c>youtube.made_for_kids</c> is required (no default); privacy comes from <c>youtube.privacy_status</c> or <see cref="YouTubeOptions.PrivacyStatus"/>; <c>youtube.publish_at</c> needs an ISO 8601 instant and the <c>private</c> status.
    /// The title is <c>youtube.title</c> or derived from the caption's first line; the caption is the description. Failures are returned, not thrown, with codes such as <c>missing_made_for_kids</c>, <c>invalid_publish_at</c>,
    /// <c>provider_not_configured</c>, <c>channel_account_not_authorized</c>, <c>invalid_init_response</c> and <c>upload_failed</c>. A timeout, transport failure or 5xx while opening the session is retryable because no video exists yet; once the bytes were sent a timeout or
    /// a 5xx is <c>outcome_unknown</c> or not retryable, since a repeat could create a duplicate video. The session location must be an https googleapis.com (or configured API) host.
    /// </remarks>
    /// <param name="content">The content, whose caption and metadata describe the video.</param>
    /// <param name="video">The video stream, sent without buffering.</param>
    /// <param name="videoLength">Length of the video in bytes.</param>
    /// <param name="videoContentType">Content type sent with the upload.</param>
    /// <param name="idempotencyKey">Sent as the idempotency header when opening the session.</param>
    /// <param name="cancellationToken">Token to cancel the upload.</param>
    /// <returns>A success result with the YouTube video id, or a classified failure.</returns>
    public async Task<PublishResult> UploadVideoAsync(
        PublishableContent content,
        Stream video,
        long videoLength,
        string videoContentType,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var accessToken = _options.AccessToken;
        if (PublishingAccountMetadata.TryGetSelectedAccount(content, out _))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, content.TenantId, content.Network, content.PlatformMetadata, cancellationToken);
            if (credential is null)
            {
                return PublishResult.Failure(
                    "channel_account_not_authorized",
                    "The selected YouTube account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return PublishResult.Failure(
                "provider_not_configured", "The YouTube adapter requires an access token.");
        }

        var (resource, hasPaidPlacement, resourceError) = BuildVideoResource(content);
        if (resourceError is not null)
        {
            return resourceError;
        }

        var parts = hasPaidPlacement ? "snippet,status,paidProductPlacementDetails" : "snippet,status";
        Uri? sessionUri;
        try
        {
            using var initRequest = new HttpRequestMessage(
                HttpMethod.Post, $"/upload/youtube/v3/videos?uploadType=resumable&part={parts}")
            {
                Content = JsonContent.Create(resource)
            };
            initRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            initRequest.Headers.Add("X-Upload-Content-Type", videoContentType);
            initRequest.Headers.Add("X-Upload-Content-Length", videoLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
            initRequest.Headers.Add(IdempotencyKeyHeader, idempotencyKey);

            var initResponse = await OutboundHttp.SendAsync(_httpClient, initRequest, _options.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (!initResponse.IsSuccessStatusCode)
            {
                // Opening a session inserts no video, so a repeat is safe even after a 5xx.
                return PublishFailures.FromHttp(
                    initResponse.StatusCode, Safe(initResponse.Body, accessToken), initResponse.Headers, serverErrorRetryable: true);
            }

            sessionUri = initResponse.Headers.Location;
        }
        catch (OutboundHttpTimeoutException)
        {
            // Opening a session inserts no video: a retry starts a new session and publishes at most once.
            return PublishFailures.Transport(
                "The YouTube upload session request timed out; retry the publish.", retryable: true, code: "request_timeout");
        }
        catch (HttpRequestException exception)
        {
            // No video exists yet, whatever happened to the request, so a repeat is safe.
            return PublishFailures.Transport(Safe(exception.Message, accessToken), retryable: true);
        }

        if (sessionUri is null)
        {
            return PublishResult.Failure("invalid_init_response", "YouTube did not return an upload session location.");
        }

        if (!IsTrustedSessionUri(sessionUri))
        {
            // The session URI carries the upload authority and receives the whole video; it must stay on Google or the configured host.
            return PublishResult.Failure("invalid_init_response", "YouTube returned an upload session location on an untrusted host.");
        }

        try
        {
            using var uploadRequest = new HttpRequestMessage(HttpMethod.Put, sessionUri)
            {
                Content = new StreamContent(video)
            };
            uploadRequest.Content.Headers.ContentLength = videoLength;
            uploadRequest.Content.Headers.ContentType = new MediaTypeHeaderValue(videoContentType);

            var uploadResponse = await OutboundHttp.SendAsync(_httpClient, uploadRequest, _options.UploadTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (!uploadResponse.IsSuccessStatusCode)
            {
                // A 429 was refused before the video was stored. A 5xx may follow a stored video, so it is not retryable:
                // the resumable protocol resumes the same session, and this client starts a new one.
                return PublishFailures.FromHttp(
                    uploadResponse.StatusCode, Safe(uploadResponse.Body, accessToken, sessionUri.Query), uploadResponse.Headers,
                    code: "upload_failed");
            }

            var uploaded = System.Text.Json.JsonSerializer.Deserialize<VideoResource>(uploadResponse.Body);
            if (uploaded?.Id is not { Length: > 0 } videoId || !YouTubeVideoId.IsValid(videoId))
            {
                return PublishFailures.OutcomeUnknown(
                    "invalid_upload_response",
                    "YouTube did not return a valid video id; the video may have been created. Check the channel before uploading again.");
            }

            return PublishResult.Success(videoId);
        }
        catch (System.Text.Json.JsonException)
        {
            return PublishFailures.OutcomeUnknown(
                "invalid_upload_response",
                "YouTube returned an unreadable upload response; the video may have been created. Check the channel before uploading again.");
        }
        catch (OutboundHttpTimeoutException)
        {
            return OutcomeUnknown();
        }
        catch (HttpRequestException exception) when (!OutboundHttp.IsDefinitelyNotSent(exception))
        {
            // The bytes may have reached YouTube and the video may exist: uploading again could create a duplicate public video.
            return OutcomeUnknown();
        }
        catch (HttpRequestException exception)
        {
            // The bytes never left, so no video exists and a repeat (a new session) is safe.
            return PublishFailures.Transport(Safe(exception.Message, accessToken, sessionUri.Query), retryable: true);
        }
    }

    // The video id is returned only by the final upload response. The session URI is not an identifier the status adapter
    // can read (and it carries the upload authority), so a lost response leaves nothing to reconcile with: the channel's
    // uploads have to be listed.
    private static PublishResult OutcomeUnknown() => PublishFailures.OutcomeUnknown(
        YouTubeErrorCodes.OutcomeUnknown,
        "The YouTube upload did not complete; the video may or may not have been created. Check the channel before uploading again.");

    private bool IsTrustedSessionUri(Uri sessionUri)
    {
        if (!sessionUri.IsAbsoluteUri || sessionUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(sessionUri.UserInfo))
        {
            return false;
        }

        var host = sessionUri.IdnHost;
        return host.Equals("googleapis.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase)
            || (_httpClient.BaseAddress is { } baseAddress && host.Equals(baseAddress.IdnHost, StringComparison.OrdinalIgnoreCase));
    }

    private static string Safe(string value, string accessToken, string? extraSecret = null)
        => OutboundHttp.SafeText(value, accessToken, extraSecret);

    private const string IdempotencyKeyHeader = "Idempotency-Key";

    private (Dictionary<string, object?> Resource, bool HasPaidPlacement, PublishResult? Error) BuildVideoResource(
        PublishableContent content)
    {
        var metadata = content.PlatformMetadata;
        if (PlatformMetadataReader.GetBool(metadata, PlatformMetadataKeys.YouTube.MadeForKids) is not { } madeForKids)
        {
            return ([], false, PublishResult.Failure(
                "missing_made_for_kids",
                "A YouTube upload requires the youtube.made_for_kids metadata value (true or false); there is no default."));
        }

        var privacy = PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.YouTube.PrivacyStatus)
            ?? _options.PrivacyStatus;
        string? publishAt = null;
        if (PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.YouTube.PublishAt) is not null)
        {
            if (PlatformMetadataReader.GetInstant(metadata, PlatformMetadataKeys.YouTube.PublishAt) is not { } instant
                || !string.Equals(privacy, "private", StringComparison.OrdinalIgnoreCase))
            {
                return ([], false, PublishResult.Failure(
                    "invalid_publish_at",
                    "youtube.publish_at must be an ISO 8601 instant and requires the private privacy status."));
            }

            publishAt = instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        }

        var snippet = new Dictionary<string, object?>
        {
            ["title"] = PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.YouTube.Title)
                ?? YouTubeAssetSpec.DeriveTitle(content.Caption),
            ["description"] = content.Caption
        };
        if (PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.YouTube.CategoryId) is { } categoryId)
        {
            snippet["categoryId"] = categoryId;
        }

        var tags = PlatformMetadataReader.GetList(metadata, PlatformMetadataKeys.YouTube.Tags);
        if (tags.Count > 0)
        {
            snippet["tags"] = tags;
        }

        var status = new Dictionary<string, object?>
        {
            ["privacyStatus"] = privacy,
            ["selfDeclaredMadeForKids"] = madeForKids
        };
        if (PlatformMetadataReader.GetBool(metadata, PlatformMetadataKeys.YouTube.ContainsSyntheticMedia) is { } synthetic)
        {
            status["containsSyntheticMedia"] = synthetic;
        }

        if (publishAt is not null)
        {
            status["publishAt"] = publishAt;
        }

        var resource = new Dictionary<string, object?> { ["snippet"] = snippet, ["status"] = status };
        var paid = PlatformMetadataReader.GetBool(metadata, PlatformMetadataKeys.YouTube.PaidPlacement);
        if (paid is { } hasPaid)
        {
            resource["paidProductPlacementDetails"] = new { hasPaidProductPlacement = hasPaid };
        }

        return (resource, paid is not null, null);
    }

    private sealed record VideoResource([property: JsonPropertyName("id")] string? Id);
}
