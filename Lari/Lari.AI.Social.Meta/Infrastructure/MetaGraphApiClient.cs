using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>
/// Facebook Page publish via the official Graph API, routed by <c>facebook.format</c>:
/// <c>text</c> and <c>link</c> posts go to <c>POST /{page-id}/feed</c> (<c>message</c>, <c>link</c>), a <c>photo</c> to
/// <c>POST /{page-id}/photos</c> with a public <c>url</c> (the bridge from <c>IObjectStorage</c> is the
/// <c>MetaContentPublishingAdapter</c>) or, per <see cref="MetaOptions.PhotoUploadMode"/>, a multipart binary upload, a <c>video</c> (a regular long video) to <c>POST /{page-id}/videos</c> through <see cref="FacebookVideoPublisher"/>, and a <c>reel</c> through the multi-step flow of
/// <see cref="FacebookReelPublisher"/>. Without the key, content without media is a text post (a link post when
/// <c>facebook.link</c> is set). Media is never dropped silently: media with a format that does not carry it fails
/// with <c>media_not_supported</c>. <c>facebook.publish_mode = unpublished</c> sends <c>published=false</c>.
/// </summary>
public sealed class MetaGraphApiClient(
    HttpClient httpClient,
    IOptions<MetaOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null,
    IFacebookReelSessionStore? reelSessions = null,
    TimeProvider? timeProvider = null) : IMetaGraphClient
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly HttpClient _httpClient = httpClient;
    private readonly MetaOptions _options = options.Value;
    private readonly FacebookReelPublisher _reels = new(httpClient, options.Value, reelSessions);
    private readonly FacebookVideoPublisher _videos = new(httpClient, options.Value);

    /// <inheritdoc/>
    public Task<PublishResult> PublishAsync(PublishableContent content, string idempotencyKey, CancellationToken cancellationToken)
        => PublishAsync(content, idempotencyKey, null, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>
    /// Validates the <c>facebook.*</c> metadata, the API version, the credential and the Page id, then the schedule and the post fields, before any request; each problem is a non-retryable failure
    /// (for example <c>invalid_api_version</c>, <c>provider_not_configured</c>, <c>channel_account_not_authorized</c>, <c>media_not_supported</c>). For a selected account the Page id is the <c>externalAccountId</c> metadata or the credential's external account id.
    /// A request that may have been applied but got no usable answer is <c>outcome_unknown</c> and not retryable (Reel uploads follow the rules of <see cref="FacebookReelPublisher"/>); only a failure that provably never left is a retryable transport error.
    /// </remarks>
    public async Task<PublishResult> PublishAsync(
        PublishableContent content,
        string idempotencyKey,
        FacebookMedia? media,
        CancellationToken cancellationToken)
    {
        var validation = FacebookMetadataValidator.Instance.Validate(content.PlatformMetadata);
        if (validation.First is { } issue)
        {
            return PublishResult.Failure(issue.Code, issue.Message);
        }

        var apiVersion = GraphApiVersion.Normalize(_options.ApiVersion);
        if (apiVersion is null)
        {
            return PublishResult.Failure("invalid_api_version", "The configured Graph API version is not valid; use a value such as v27.0.");
        }

        var accessToken = _options.AccessToken;
        var pageId = _options.PageId;
        if (PublishingAccountMetadata.TryGetSelectedAccount(content, out _))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, content.TenantId, content.Network, content.PlatformMetadata, cancellationToken);
            if (credential is null)
            {
                return PublishResult.Failure(
                    "channel_account_not_authorized",
                    "The selected Facebook account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
            pageId = PublishingAccountMetadata.GetExternalAccountId(content) ?? credential.Account.ExternalAccountId;
        }

        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(pageId))
        {
            return PublishResult.Failure(
                "provider_not_configured", "The Meta adapter requires a page access token and a page id.");
        }

        if (!GraphPageId.IsValid(pageId))
        {
            return PublishResult.Failure(GraphPageId.InvalidCode, GraphPageId.InvalidMessage);
        }

        var metadata = FacebookPublishMetadata.Read(content.PlatformMetadata);
        var format = metadata.Format ?? (metadata.Link is null ? PlatformMetadataKeys.Facebook.FormatText : PlatformMetadataKeys.Facebook.FormatLink);
        var carriesMedia = format is PlatformMetadataKeys.Facebook.FormatPhoto or PlatformMetadataKeys.Facebook.FormatReel or PlatformMetadataKeys.Facebook.FormatVideo;
        if (!carriesMedia && (content.MediaStorageKeys.Count > 0 || media is not null))
        {
            return PublishResult.Failure(
                "media_not_supported",
                "Media is only published with facebook.format = photo, reel or video; a text or link post carries none.");
        }

        var (scheduledAt, scheduleFailure) = FacebookSchedule.Resolve(content, metadata, _time);
        if (scheduleFailure is not null)
        {
            return scheduleFailure;
        }

        var (fields, fieldFailure) = FacebookPostFields.Resolve(format, metadata);
        if (fieldFailure is not null)
        {
            return fieldFailure;
        }

        try
        {
            return format switch
            {
                PlatformMetadataKeys.Facebook.FormatPhoto => await PublishPhotoAsync(
                    content, metadata, media, apiVersion, pageId, accessToken, scheduledAt, fields, cancellationToken).ConfigureAwait(false),
                PlatformMetadataKeys.Facebook.FormatVideo => await _videos.PublishAsync(
                    content, metadata, media, apiVersion, pageId, accessToken, scheduledAt, fields, cancellationToken).ConfigureAwait(false),
                PlatformMetadataKeys.Facebook.FormatReel => await _reels.PublishAsync(
                    content, metadata, media, idempotencyKey, apiVersion, pageId, accessToken, scheduledAt, fields, cancellationToken).ConfigureAwait(false),
                _ => await PublishFeedPostAsync(
                    content, metadata, format, idempotencyKey, apiVersion, pageId, accessToken, scheduledAt, fields, cancellationToken).ConfigureAwait(false),
            };
        }
        catch (HttpRequestException exception) when (format != PlatformMetadataKeys.Facebook.FormatReel && !GraphHttp.IsDefinitelyNotSent(exception))
        {
            // The write may have been applied by Facebook (timeout, reset, truncated response): retrying could publish a
            // duplicate, so it is not retryable. Only a failure before a connection existed is a plain transport error.
            // The feed and photo endpoints return the post id only in the response, so a lost response leaves none.
            return PublishFailures.OutcomeUnknown(
                FacebookErrorCodes.OutcomeUnknown,
                "The Facebook request did not complete; the post may or may not have been published. Check the Page before publishing again.");
        }
        catch (HttpRequestException exception)
        {
            // The request never left, so nothing was posted and a repeat is safe.
            return PublishFailures.Transport(FacebookGraphErrors.ExceptionText(exception, accessToken), retryable: true);
        }
        catch (System.Text.Json.JsonException)
        {
            return PublishFailures.OutcomeUnknown("invalid_publish_response", "Facebook returned a response that is not valid JSON.");
        }
    }

    private async Task<PublishResult> PublishFeedPostAsync(
        PublishableContent content,
        FacebookPublishMetadata metadata,
        string format,
        string idempotencyKey,
        string apiVersion,
        string pageId,
        string accessToken,
        DateTimeOffset? scheduledAt,
        IReadOnlyList<KeyValuePair<string, object>> fields,
        CancellationToken cancellationToken)
    {
        var isLink = format == PlatformMetadataKeys.Facebook.FormatLink;
        if (!isLink && string.IsNullOrWhiteSpace(content.Caption))
        {
            return PublishResult.Failure("empty_caption", "A Facebook Page post must contain a caption.");
        }

        var body = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(content.Caption))
        {
            body["message"] = content.Caption;
        }

        if (isLink)
        {
            body["link"] = metadata.Link;
        }

        body["published"] = !metadata.Unpublished && scheduledAt is null;
        if (scheduledAt is { } scheduled)
        {
            body["scheduled_publish_time"] = FacebookSchedule.ToUnixSeconds(scheduled);
        }

        foreach (var field in fields)
        {
            body[field.Key] = field.Value;
        }

        body["access_token"] = accessToken;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/{apiVersion}/{pageId}/feed")
        {
            Content = JsonContent.Create(body)
        };

        var response = await GraphHttp.SendAsync(_httpClient, request, _options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<FeedResponse>(response.Body);
            return PublishResult.Success(parsed?.Id ?? idempotencyKey);
        }

        return FacebookGraphErrors.ToFailure(response.StatusCode, response.Body, response.Headers, accessToken);
    }

    private async Task<PublishResult> PublishPhotoAsync(
        PublishableContent content,
        FacebookPublishMetadata metadata,
        FacebookMedia? media,
        string apiVersion,
        string pageId,
        string accessToken,
        DateTimeOffset? scheduledAt,
        IReadOnlyList<KeyValuePair<string, object>> fields,
        CancellationToken cancellationToken)
    {
        if (media is null)
        {
            return PublishResult.Failure(
                "media_required",
                content.MediaStorageKeys.Count == 0
                    ? "A photo post requires exactly one image; none was provided."
                    : "The image of a photo post must be resolved by the publishing adapter before it reaches the client.");
        }

        var mode = _options.PhotoUploadMode;
        if (mode == FacebookPhotoUploadMode.Binary
            || (mode == FacebookPhotoUploadMode.Auto && string.IsNullOrWhiteSpace(media.PublicUrl)))
        {
            return await PublishPhotoBinaryAsync(
                content, metadata, media, apiVersion, pageId, accessToken, scheduledAt, fields, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(media.PublicUrl))
        {
            return PublishResult.Failure(
                "public_url_unsupported",
                "A photo post needs a public URL for the image, and this storage cannot produce one.");
        }

        var body = new Dictionary<string, object?>
        {
            ["url"] = media.PublicUrl,
            ["published"] = !metadata.Unpublished && scheduledAt is null,
            ["access_token"] = accessToken,
        };
        if (!string.IsNullOrWhiteSpace(content.Caption))
        {
            body["caption"] = content.Caption;
        }

        if (scheduledAt is { } scheduled)
        {
            // published=false with scheduled_publish_time on the photo endpoint is to be confirmed in the live run.
            body["scheduled_publish_time"] = FacebookSchedule.ToUnixSeconds(scheduled);
        }

        foreach (var field in fields)
        {
            body[field.Key] = field.Value;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/{apiVersion}/{pageId}/photos")
        {
            Content = JsonContent.Create(body)
        };

        var response = await GraphHttp.SendAsync(_httpClient, request, _options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        return ReadPhotoResponse(response, accessToken);
    }

    /// <summary>
    /// Uploads the photo as <c>multipart/form-data</c> to <c>POST /{page-id}/photos</c>: the image as the file part
    /// <c>source</c> streamed from the storage, and <c>published</c>, <c>caption</c> and <c>scheduled_publish_time</c> as
    /// form fields. The token is sent as <c>Authorization: Bearer</c>, never in the URL. To be confirmed in the live run:
    /// the part name <c>source</c>, that the bearer header is accepted for multipart (otherwise an <c>access_token</c> form
    /// field is the fallback), Meta's real maximum photo size and the response shape.
    /// </summary>
    private async Task<PublishResult> PublishPhotoBinaryAsync(
        PublishableContent content,
        FacebookPublishMetadata metadata,
        FacebookMedia media,
        string apiVersion,
        string pageId,
        string accessToken,
        DateTimeOffset? scheduledAt,
        IReadOnlyList<KeyValuePair<string, object>> fields,
        CancellationToken cancellationToken)
    {
        if (media.SizeBytes > _options.MaxPhotoUploadBytes)
        {
            return PublishResult.Failure(
                "asset_too_large",
                $"The image is {media.SizeBytes} bytes; the configured upload cap (MetaOptions.MaxPhotoUploadBytes) is {_options.MaxPhotoUploadBytes} bytes.");
        }

        var stream = await media.OpenRead(cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return PublishResult.Failure("asset_not_found", $"No stored object was found for key '{media.StorageKey}'.");
        }

        try
        {
            using var form = new MultipartFormDataContent();
            var file = new StreamContent(stream);
            if (System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(media.ContentType, out var contentType))
            {
                file.Headers.ContentType = contentType;
            }

            form.Add(file, "source", "photo");
            form.Add(new StringContent(
                (!metadata.Unpublished && scheduledAt is null) ? "true" : "false"), "published");
            if (!string.IsNullOrWhiteSpace(content.Caption))
            {
                form.Add(new StringContent(content.Caption), "caption");
            }

            if (scheduledAt is { } scheduled)
            {
                form.Add(new StringContent(
                    FacebookSchedule.ToUnixSeconds(scheduled).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    "scheduled_publish_time");
            }

            foreach (var field in fields)
            {
                form.Add(
                    new StringContent(Convert.ToString(field.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty),
                    field.Key);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"/{apiVersion}/{pageId}/photos") { Content = form };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            var response = await GraphHttp.SendAsync(_httpClient, request, _options.PhotoUploadTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return ReadPhotoResponse(response, accessToken);
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static PublishResult ReadPhotoResponse(GraphResponse response, string accessToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            return FacebookGraphErrors.ToFailure(response.StatusCode, response.Body, response.Headers, accessToken);
        }

        // The post id identifies the Page post; the photo id is the fallback (an unpublished photo may have no post id).
        var parsed = System.Text.Json.JsonSerializer.Deserialize<PhotoResponse>(response.Body);
        return (parsed?.PostId ?? parsed?.Id) is { Length: > 0 } externalId
            ? PublishResult.Success(externalId)
            : PublishFailures.OutcomeUnknown("invalid_publish_response", "Facebook did not return a photo or post id.");
    }

    private sealed record FeedResponse([property: JsonPropertyName("id")] string? Id);

    private sealed record PhotoResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("post_id")] string? PostId);
}
