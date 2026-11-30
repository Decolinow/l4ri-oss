using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Application;
using Lari.AI.Social.Ports;
using Lari.AI.Social.TikTok.Configuration;
using Lari.AI.Social.TikTok.Domain;
using Lari.AI.Social.TikTok.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.TikTok.Infrastructure;

/// <summary>
/// TikTok video publish via the official Content Posting API's
/// <c>FILE_UPLOAD</c> source: <c>POST /v2/post/publish/video/init/</c>
/// followed by sequential chunked <c>PUT</c>s of the video stream to the
/// returned upload URL (see <see cref="TikTokOptions.ChunkSizeBytes"/>). A
/// successful call means the video was accepted for
/// asynchronous processing (TikTok's own moderation/publish pipeline) — this
/// client does not poll <c>/v2/post/publish/status/fetch/</c> for the final
/// published state, the same "accepted, not yet confirmed live" scope every
/// other adapter in this codebase (Meta, LinkedIn, X) already has for its
/// own platform's async behavior.
/// </summary>
public sealed class TikTokApiClient(
    HttpClient httpClient,
    IOptions<TikTokOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : ITikTokClient
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly TikTokOptions _options = options.Value;

    /// <summary>Publishes a video through the Content Posting API (init request, then chunked uploads).</summary>
    /// <remarks>
    /// The mode comes from the <c>tiktok.mode</c> metadata or <see cref="TikTokOptions.DefaultMode"/>: <c>inbox</c> uses <c>/v2/post/publish/inbox/video/init/</c>, <c>direct</c> uses <c>/v2/post/publish/video/init/</c> and requires the
    /// <c>tiktok.privacy_level</c> metadata. A direct post first queries the creator info and fails closed when it cannot be read or does not allow the privacy level; a known maximum duration is checked when the duration metadata is set.
    /// Failures are returned, not thrown, with codes such as <c>invalid_mode</c>, <c>invalid_asset</c>, <c>provider_not_configured</c>, <c>channel_account_not_authorized</c>, <c>invalid_init_response</c>,
    /// <c>invalid_upload_url</c> and <c>upload_failed</c>. A failed upload carries the publish id as <c>ReconciliationId</c>. After an unclear init failure the publish is retryable only when
    /// <see cref="TikTokOptions.IdempotencyKeyHonoured"/> is set or the request provably never left.
    /// </remarks>
    /// <param name="content">The content, whose metadata selects mode, privacy level and caption fields.</param>
    /// <param name="video">The video stream, read sequentially.</param>
    /// <param name="videoLength">Length of the video in bytes; must be positive.</param>
    /// <param name="videoContentType">Content type sent with each chunk.</param>
    /// <param name="idempotencyKey">Sent as the idempotency header of the init request.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>A success result carrying the TikTok publish id, or a classified failure.</returns>
    public async Task<PublishResult> PublishVideoAsync(
        PublishableContent content,
        Stream video,
        long videoLength,
        string videoContentType,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var mode = PlatformMetadataReader.GetString(content.PlatformMetadata, PlatformMetadataKeys.TikTok.Mode) ?? _options.DefaultMode;
        var inbox = string.Equals(mode, "inbox", StringComparison.OrdinalIgnoreCase);
        if (!inbox && !string.Equals(mode, "direct", StringComparison.OrdinalIgnoreCase))
        {
            return PublishResult.Failure("invalid_mode", "The TikTok mode (tiktok.mode metadata or the DefaultMode option) must be 'direct' or 'inbox'.");
        }

        if (videoLength <= 0)
        {
            return PublishResult.Failure("invalid_asset", "The video is empty.");
        }

        var (accessToken, credentialFailure) = await ResolveAccessTokenAsync(content, cancellationToken).ConfigureAwait(false);
        if (credentialFailure is not null)
        {
            return credentialFailure;
        }

        var privacyLevel = PlatformMetadataReader.GetString(content.PlatformMetadata, PlatformMetadataKeys.TikTok.PrivacyLevel);
        if (!inbox && privacyLevel is null)
        {
            return PublishResult.Failure(
                "missing_privacy_level",
                "A TikTok direct post requires the tiktok.privacy_level metadata value; there is no default.");
        }

        var durationSeconds = PlatformMetadataReader.GetInt(content.PlatformMetadata, PlatformMetadataKeys.TikTok.VideoDurationSeconds);
        if (!inbox || durationSeconds is not null)
        {
            var creatorInfo = await QueryCreatorInfoCoreAsync(accessToken!, cancellationToken).ConfigureAwait(false);

            // A direct post must not skip the privacy and duration rules because the answer could not be read: it fails
            // closed. An inbox post (the creator finishes it in the app) keeps the best-effort check.
            if (!inbox && creatorInfo is not { PrivacyLevelOptions.Count: > 0 })
            {
                return PublishResult.Failure(
                    "creator_info_unavailable",
                    "The creator account's posting options could not be read, so the direct post was not sent; try again later.");
            }

            if (!inbox
                && creatorInfo is { PrivacyLevelOptions.Count: > 0 }
                && !creatorInfo.PrivacyLevelOptions.Contains(privacyLevel!, StringComparer.Ordinal))
            {
                return PublishResult.Failure(
                    "privacy_level_not_allowed",
                    $"The creator account does not allow the privacy level '{privacyLevel}'.");
            }

            if (durationSeconds is { } duration
                && creatorInfo?.MaxVideoPostDurationSeconds is { } maxDuration
                && duration > maxDuration)
            {
                return PublishResult.Failure(
                    "video_too_long",
                    $"The video is {duration} seconds; the creator account allows at most {maxDuration}.");
            }
        }

        var plan = ChunkPlan.Create(videoLength, _options.ChunkSizeBytes);
        var sourceInfo = new
        {
            source = "FILE_UPLOAD",
            video_size = videoLength,
            chunk_size = plan.ChunkSize,
            total_chunk_count = plan.Count
        };

        InitResponse? init;
        try
        {
            using var initRequest = new HttpRequestMessage(
                HttpMethod.Post, inbox ? "/v2/post/publish/inbox/video/init/" : "/v2/post/publish/video/init/")
            {
                Content = inbox
                    ? JsonContent.Create(new { source_info = sourceInfo })
                    : JsonContent.Create(new { post_info = BuildPostInfo(content, privacyLevel!), source_info = sourceInfo })
            };
            initRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            initRequest.Headers.Add(IdempotencyKeyHeader, idempotencyKey);

            var initResponse = await OutboundHttp.SendAsync(
                _httpClient, initRequest, _options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            if (!initResponse.IsSuccessStatusCode)
            {
                // A redirect is not followed: its status is the failure code.
                return TikTokErrorMapper.FromResponse(initResponse.StatusCode, initResponse.Body, accessToken, initResponse.Headers);
            }

            init = System.Text.Json.JsonSerializer.Deserialize<InitResponse>(initResponse.Body);
        }
        catch (OutboundHttpTimeoutException)
        {
            // The init request may have reached TikTok and opened a publish. Retrying is safe only when the endpoint is
            // known to honour the idempotency key.
            return OutcomeUnknown();
        }
        catch (OutboundHttpResponseTooLargeException)
        {
            return ResponseTooLarge();
        }
        catch (HttpRequestException exception)
        {
            // The init request may have reached TikTok. A retry is safe only when it provably did not leave, or when
            // the endpoint is known to honour the idempotency key.
            var notSent = OutboundHttp.IsDefinitelyNotSent(exception) || TikTokErrorMapper.RequestNeverSent(exception);
            return PublishResult.Failure(
                "transport_error",
                TikTokErrorMapper.Sanitize(exception.Message, accessToken),
                retryable: _options.IdempotencyKeyHonoured || notSent,
                notSent ? PublishErrorKinds.TransportError : PublishErrorKinds.OutcomeUnknown);
        }
        catch (System.Text.Json.JsonException)
        {
            return PublishResult.Failure("invalid_init_response", "TikTok returned an unreadable init response.");
        }

        if (init?.Error is { Code: not (null or "ok") } error)
        {
            return TikTokErrorMapper.FromCode(error.Code, error.Message, accessToken);
        }

        if (init?.Data?.PublishId is not { Length: > 0 } publishId
            || init.Data.UploadUrl is not { Length: > 0 } uploadUrl)
        {
            return PublishResult.Failure("invalid_init_response", "TikTok did not return a publish id and upload url.");
        }

        if (!IsAcceptableUploadUrl(uploadUrl))
        {
            return PublishResult.Failure(
                "invalid_upload_url", "TikTok returned an upload URL that is not an absolute https URL without user info; no video was sent.");
        }

        var uploadFailure = await UploadChunksAsync(
            uploadUrl, video, videoLength, videoContentType, plan, cancellationToken).ConfigureAwait(false);
        if (uploadFailure is not null)
        {
            // The init succeeded, so TikTok knows this publish id: the status adapter can read how far it got. A retry of
            // the publish opens a new publish id; TikTok is not expected to publish an upload that was never completed
            // (not confirmed live), so the retry flags stay as they were.
            return uploadFailure with { ReconciliationId = publishId };
        }

        return PublishResult.Success(publishId);
    }

    /// <summary>
    /// Sends the video to the signed upload URL one chunk at a time, in order, each with its own
    /// <c>Content-Range</c>. The URL is signed, so no credential is sent to it and it is never logged.
    /// </summary>
    private async Task<PublishResult?> UploadChunksAsync(
        string uploadUrl,
        Stream video,
        long videoLength,
        string videoContentType,
        ChunkPlan plan,
        CancellationToken cancellationToken)
    {
        var largest = (int)Math.Max(plan.ChunkSize, plan.LastChunkSize);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(largest);
        try
        {
            long offset = 0;
            for (var index = 0; index < plan.Count; index++)
            {
                var length = index == plan.Count - 1 ? plan.LastChunkSize : plan.ChunkSize;
                try
                {
                    await video.ReadExactlyAsync(buffer.AsMemory(0, (int)length), cancellationToken).ConfigureAwait(false);
                }
                catch (EndOfStreamException)
                {
                    return PublishResult.Failure(
                        "upload_failed", "The video stream ended before the declared length was read.");
                }

                try
                {
                    using var uploadRequest = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
                    {
                        Content = new ByteArrayContent(buffer, 0, (int)length)
                    };
                    uploadRequest.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(videoContentType);
                    uploadRequest.Content.Headers.ContentRange =
                        new System.Net.Http.Headers.ContentRangeHeaderValue(offset, offset + length - 1, videoLength);

                    var uploadResponse = await OutboundHttp.SendAsync(
                        _httpClient, uploadRequest, _options.UploadTimeoutSeconds, cancellationToken).ConfigureAwait(false);
                    if (!uploadResponse.IsSuccessStatusCode)
                    {
                        // A redirect from the upload host is a failure carrying its status, never followed.
                        return PublishFailures.FromHttp(
                            uploadResponse.StatusCode,
                            TikTokErrorMapper.Sanitize(uploadResponse.Body),
                            uploadResponse.Headers,
                            serverErrorRetryable: true,
                            code: "upload_failed");
                    }
                }
                catch (OutboundHttpTimeoutException)
                {
                    // A chunk is addressed by its Content-Range, so sending it again is safe.
                    return PublishFailures.Transport(
                        "The TikTok chunk upload timed out; retry the publish.", retryable: true, code: "request_timeout");
                }
                catch (OutboundHttpResponseTooLargeException)
                {
                    return ResponseTooLarge();
                }
                catch (HttpRequestException exception)
                {
                    return PublishFailures.Transport(TikTokErrorMapper.Sanitize(exception.Message), retryable: true);
                }

                offset += length;
            }

            return null;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// TikTok chunk rules: a video not larger than one chunk is sent whole; otherwise the chunk count is the
    /// video size divided by the chunk size, rounded down, and the last chunk absorbs the remainder.
    /// </summary>
    private readonly record struct ChunkPlan(long ChunkSize, long Count, long LastChunkSize)
    {
        public static ChunkPlan Create(long videoLength, long configuredChunkSize)
        {
            var chunkSize = Math.Max(1, configuredChunkSize);
            if (videoLength <= chunkSize)
            {
                return new ChunkPlan(Math.Max(1, videoLength), 1, videoLength);
            }

            var count = videoLength / chunkSize;
            return new ChunkPlan(chunkSize, count, videoLength - (count - 1) * chunkSize);
        }
    }

    /// <summary>Queries the creator account's allowed privacy levels and limits.</summary>
    /// <param name="content">The content that selects the account (and so the credential) to query for.</param>
    /// <param name="cancellationToken">Token to cancel the query.</param>
    /// <returns>The creator info, or <c>null</c> when no credential is available or the query could not be completed.</returns>
    public async Task<TikTokCreatorInfo?> QueryCreatorInfoAsync(
        PublishableContent content, CancellationToken cancellationToken)
    {
        var (accessToken, failure) = await ResolveAccessTokenAsync(content, cancellationToken).ConfigureAwait(false);
        return failure is not null
            ? null
            : await QueryCreatorInfoCoreAsync(accessToken!, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string? AccessToken, PublishResult? Failure)> ResolveAccessTokenAsync(
        PublishableContent content, CancellationToken cancellationToken)
    {
        var accessToken = _options.AccessToken;
        if (PublishingAccountMetadata.TryGetSelectedAccount(content, out _))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, content.TenantId, content.Network, content.PlatformMetadata, cancellationToken);
            if (credential is null)
            {
                return (null, PublishResult.Failure(
                    "channel_account_not_authorized",
                    "The selected TikTok account could not provide an active publishing credential."));
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return (null, PublishResult.Failure(
                "provider_not_configured", "The TikTok adapter requires an access token."));
        }

        return (accessToken, null);
    }

    private async Task<TikTokCreatorInfo?> QueryCreatorInfoCoreAsync(string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v2/post/publish/creator_info/query/")
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            var response = await OutboundHttp.SendAsync(
                _httpClient, request, _options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var parsed = System.Text.Json.JsonSerializer.Deserialize<CreatorInfoResponse>(response.Body);
            if (parsed?.Data is null || parsed.Error is { Code: not (null or "ok") })
            {
                return null;
            }

            return new TikTokCreatorInfo(
                parsed.Data.PrivacyLevelOptions ?? [],
                parsed.Data.MaxVideoPostDurationSec,
                parsed.Data.CommentDisabled,
                parsed.Data.DuetDisabled,
                parsed.Data.StitchDisabled);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>An upload URL is used only when TikTok returned an absolute https URL without user info.</summary>
    private static bool IsAcceptableUploadUrl(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(uri.UserInfo);

    // The init answer carries the publish id, so a lost answer leaves no identifier to read the status of.
    private PublishResult OutcomeUnknown() => PublishFailures.OutcomeUnknown(
        TikTokErrorMapper.OutcomeUnknownCode,
        "The TikTok init request did not complete; a publish may or may not have been opened. Check the account before publishing again.")
        with { Retryable = _options.IdempotencyKeyHonoured };

    private static PublishResult ResponseTooLarge() => PublishResult.Failure(
        TikTokErrorMapper.ResponseTooLargeCode, "The TikTok response exceeded the size limit.", false, PublishErrorKinds.OutcomeUnknown);

    private static Dictionary<string, object?> BuildPostInfo(PublishableContent content, string privacyLevel)
    {
        var metadata = content.PlatformMetadata;
        var postInfo = new Dictionary<string, object?>
        {
            ["title"] = content.Caption,
            ["privacy_level"] = privacyLevel
        };

        AddBool(postInfo, "disable_comment", metadata, PlatformMetadataKeys.TikTok.DisableComment);
        AddBool(postInfo, "disable_duet", metadata, PlatformMetadataKeys.TikTok.DisableDuet);
        AddBool(postInfo, "disable_stitch", metadata, PlatformMetadataKeys.TikTok.DisableStitch);
        AddBool(postInfo, "brand_content_toggle", metadata, PlatformMetadataKeys.TikTok.BrandContent);
        AddBool(postInfo, "brand_organic_toggle", metadata, PlatformMetadataKeys.TikTok.BrandOrganic);
        AddBool(postInfo, "is_aigc", metadata, PlatformMetadataKeys.TikTok.IsAigc);
        if (PlatformMetadataReader.GetInt(metadata, PlatformMetadataKeys.TikTok.CoverMs) is { } coverMs)
        {
            postInfo["video_cover_timestamp_ms"] = coverMs;
        }

        return postInfo;
    }

    private static void AddBool(
        Dictionary<string, object?> target, string name, IReadOnlyDictionary<string, string>? metadata, string key)
    {
        if (PlatformMetadataReader.GetBool(metadata, key) is { } value)
        {
            target[name] = value;
        }
    }

    private sealed record InitResponse(
        [property: JsonPropertyName("data")] InitData? Data,
        [property: JsonPropertyName("error")] InitError? Error);

    private sealed record InitData(
        [property: JsonPropertyName("publish_id")] string? PublishId,
        [property: JsonPropertyName("upload_url")] string? UploadUrl);

    private sealed record CreatorInfoResponse(
        [property: JsonPropertyName("data")] CreatorInfoData? Data,
        [property: JsonPropertyName("error")] InitError? Error);

    private sealed record CreatorInfoData(
        [property: JsonPropertyName("privacy_level_options")] List<string>? PrivacyLevelOptions,
        [property: JsonPropertyName("max_video_post_duration_sec")] int? MaxVideoPostDurationSec,
        [property: JsonPropertyName("comment_disabled")] bool CommentDisabled,
        [property: JsonPropertyName("duet_disabled")] bool DuetDisabled,
        [property: JsonPropertyName("stitch_disabled")] bool StitchDisabled);

    private sealed record InitError(
        [property: JsonPropertyName("code")] string? Code,
        [property: JsonPropertyName("message")] string? Message);
}
