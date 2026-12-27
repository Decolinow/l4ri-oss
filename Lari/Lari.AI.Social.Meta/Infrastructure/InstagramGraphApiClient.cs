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
/// Instagram publish via the official Graph API Content Publishing flow:
/// <c>POST /{ig-user-id}/media</c> creates a media container from a public
/// <c>image_url</c>/<c>video_url</c> (this client never uploads
/// bytes itself), then <c>POST /{ig-user-id}/media_publish</c> publishes it.
/// Between the two calls the client polls the container's <c>status_code</c>
/// (<see cref="InstagramOptions.ContainerPollAttempts"/> times, spaced by
/// <see cref="InstagramOptions.ContainerPollIntervalSeconds"/>) and publishes
/// only when it is <c>FINISHED</c>. <c>ERROR</c> and <c>EXPIRED</c> are
/// permanent failures; a container still processing when the attempts run out
/// is a retryable <c>container_not_ready</c> failure. Every call runs under <see cref="InstagramOptions.RequestTimeoutSeconds"/>
/// and reads a bounded response; a timeout of <c>media_publish</c> is the non-retryable <c>instagram_outcome_unknown</c>.
/// </summary>
public sealed class InstagramGraphApiClient(
    HttpClient httpClient,
    IOptions<InstagramOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null,
    IInstagramContainerStore? containerStore = null) : IInstagramClient
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly InstagramOptions _options = options.Value;

    /// <summary>The configured Graph API version in its path form (<c>v19.0</c>), or null when it is not a valid version.</summary>
    private string? ApiVersion => GraphApiVersion.Normalize(_options.ApiVersion);

    /// <summary>A container lives 24 hours at Instagram; it is remembered for slightly less.</summary>
    private static readonly TimeSpan ContainerLifetime = TimeSpan.FromHours(23);

    /// <inheritdoc/>
    public Task<PublishResult> PublishAsync(
        PublishableContent content,
        string mediaUrl,
        bool isVideo,
        string idempotencyKey,
        CancellationToken cancellationToken)
        => PublishAsync(content, mediaUrl, isVideo, idempotencyKey, null, cancellationToken);

    /// <inheritdoc/>
    public Task<PublishResult> PublishAsync(
        PublishableContent content,
        IReadOnlyList<InstagramMediaItem> media,
        string idempotencyKey,
        string? coverUrl,
        CancellationToken cancellationToken)
        => PublishMediaAsync(content, media, idempotencyKey, coverUrl, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>
    /// Failures before any request are non-retryable: <c>invalid_sponsor_ids</c> (more than two), <c>invalid_api_version</c>, <c>channel_account_not_authorized</c>, <c>provider_not_configured</c> and an invalid account id.
    /// A container remembered for the tenant and idempotency key is reused. A container that stays unready is a retryable <c>container_not_ready</c>; an <c>ERROR</c> container is permanent and is forgotten.
    /// Only the <c>media_publish</c> call can publish, and a timeout or an unclear transport failure there is <c>outcome_unknown</c> (not retryable); a 5xx there is not retryable either.
    /// </remarks>
    public async Task<PublishResult> PublishAsync(
        PublishableContent content,
        string mediaUrl,
        bool isVideo,
        string idempotencyKey,
        string? coverUrl,
        CancellationToken cancellationToken)
        => await PublishMediaAsync(content, [new InstagramMediaItem(mediaUrl, isVideo)], idempotencyKey, coverUrl, cancellationToken)
            .ConfigureAwait(false);

    private async Task<PublishResult> PublishMediaAsync(
        PublishableContent content,
        IReadOnlyList<InstagramMediaItem> media,
        string idempotencyKey,
        string? coverUrl,
        CancellationToken cancellationToken)
    {
        var validation = InstagramAssetSpec.Validate(content);
        if (validation is not null || media.Count != content.MediaStorageKeys.Count || media.Any(item => string.IsNullOrWhiteSpace(item.PublicUrl)))
        {
            return PublishResult.Failure("invalid_asset", validation ?? "Every Instagram media attachment needs a public URL.");
        }

        if (media.Count > 1 && coverUrl is not null)
        {
            return PublishResult.Failure("invalid_asset", "Instagram carousel items do not accept a separate cover asset.");
        }

        var sponsorIds = PlatformMetadataReader.GetList(content.PlatformMetadata, PlatformMetadataKeys.Instagram.SponsorIds);
        if (sponsorIds.Count > 2)
        {
            return PublishResult.Failure(
                "invalid_sponsor_ids", "Instagram accepts at most two branded content sponsor ids.");
        }

        if (ApiVersion is null)
        {
            return PublishResult.Failure("invalid_api_version", "The configured Graph API version is not valid; use a value such as v19.0.");
        }

        var accessToken = _options.AccessToken;
        var igUserId = _options.IgUserId;
        if (PublishingAccountMetadata.TryGetSelectedAccount(content, out _))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, content.TenantId, content.Network, content.PlatformMetadata, cancellationToken);
            if (credential is null)
            {
                return PublishResult.Failure(
                    "channel_account_not_authorized",
                    "The selected Instagram account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
            igUserId = PublishingAccountMetadata.GetExternalAccountId(content) ?? credential.Account.ExternalAccountId;
        }

        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(igUserId))
        {
            return PublishResult.Failure(
                "provider_not_configured", "The Instagram adapter requires an access token and an IG user id.");
        }

        if (!GraphNumericId.IsValid(igUserId))
        {
            return PublishResult.Failure(InstagramErrorCodes.InvalidAccountId, "The Instagram account id must contain only digits.");
        }

        var tenantKey = content.TenantId ?? string.Empty;
        var creationId = containerStore is null
            ? null
            : await containerStore.GetAsync(tenantKey, idempotencyKey, cancellationToken).ConfigureAwait(false);
        if (creationId is not null && !GraphNumericId.IsValid(creationId))
        {
            // A remembered id that is not numeric is never placed in a path; the container is created again.
            await containerStore!.RemoveAsync(tenantKey, idempotencyKey, cancellationToken).ConfigureAwait(false);
            creationId = null;
        }

        if (creationId is null)
        {
            var (createdId, createFailure) = await CreateContainerAsync(
                content, media, coverUrl, sponsorIds, igUserId, accessToken, cancellationToken).ConfigureAwait(false);
            if (createFailure is not null)
            {
                return createFailure;
            }

            creationId = createdId!;
            if (containerStore is not null)
            {
                await containerStore.SetAsync(
                    tenantKey, idempotencyKey, creationId, DateTimeOffset.UtcNow.Add(ContainerLifetime), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var containerFailure = await WaitForContainerAsync(creationId, accessToken, cancellationToken).ConfigureAwait(false);
        if (containerFailure is not null)
        {
            if (containerStore is not null && containerFailure.ErrorCode == "container_error")
            {
                await containerStore.RemoveAsync(tenantKey, idempotencyKey, cancellationToken).ConfigureAwait(false);
            }

            return containerFailure;
        }

        try
        {
            using var publishRequest = new HttpRequestMessage(
                HttpMethod.Post, $"/{ApiVersion}/{igUserId}/media_publish")
            {
                Content = JsonContent.Create(new { creation_id = creationId, access_token = accessToken })
            };

            var publishResponse = await GraphHttp.SendAsync(_httpClient, publishRequest, _options.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (!publishResponse.IsSuccessStatusCode)
            {
                // A 5xx is not retryable here: the publish may have been applied. The container id is not offered as a
                // reconciliation id because the status adapter reads a ready container as published (see the Meta guide).
                return FacebookGraphErrors.ToInstagramFailure(
                    publishResponse.StatusCode, publishResponse.Body, publishResponse.Headers, serverErrorRetryable: false, accessToken);
            }

            var published = System.Text.Json.JsonSerializer.Deserialize<MediaContainerResponse>(publishResponse.Body);
            if (published?.Id is { Length: > 0 } && containerStore is not null)
            {
                await containerStore.RemoveAsync(tenantKey, idempotencyKey, cancellationToken).ConfigureAwait(false);
            }

            return published?.Id is { Length: > 0 } mediaId
                ? PublishResult.Success(mediaId)
                : PublishFailures.OutcomeUnknown(
                    "invalid_publish_response",
                    "Instagram did not return a published media id; the media may have been published. Check the account before publishing again.");
        }
        catch (GraphTimeoutException)
        {
            // The container stays remembered: a manual retry reuses it and the status poll refuses a published container.
            return OutcomeUnknown();
        }
        catch (HttpRequestException exception) when (!GraphHttp.IsDefinitelyNotSent(exception))
        {
            return OutcomeUnknown();
        }
        catch (HttpRequestException exception)
        {
            // The request never left, so nothing was published and a repeat is safe.
            return PublishFailures.Transport(Safe(exception.Message, accessToken), retryable: true);
        }
    }

    private static PublishResult OutcomeUnknown() => PublishFailures.OutcomeUnknown(
        InstagramErrorCodes.OutcomeUnknown,
        "The Instagram publish request did not complete; the media may or may not have been published. Check the account before publishing again.");

    private async Task<(string? Id, PublishResult? Failure)> CreateContainerAsync(
        PublishableContent content,
        IReadOnlyList<InstagramMediaItem> media,
        string? coverUrl,
        IReadOnlyList<string> sponsorIds,
        string igUserId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        if (media.Count == 1)
        {
            return await CreateRawContainerAsync(
                BuildContainerBody(content, media[0].PublicUrl, media[0].IsVideo, coverUrl, sponsorIds, accessToken),
                igUserId,
                accessToken,
                cancellationToken).ConfigureAwait(false);
        }

        var childIds = new List<string>(media.Count);
        foreach (var item in media)
        {
            var (childId, childFailure) = await CreateRawContainerAsync(
                BuildCarouselChildBody(item, accessToken), igUserId, accessToken, cancellationToken).ConfigureAwait(false);
            if (childFailure is not null)
            {
                return (null, childFailure);
            }

            var childFailureToProcess = await WaitForContainerAsync(childId!, accessToken, cancellationToken).ConfigureAwait(false);
            if (childFailureToProcess is not null)
            {
                return (null, childFailureToProcess);
            }

            childIds.Add(childId!);
        }

        return await CreateRawContainerAsync(
            BuildCarouselContainerBody(content, childIds, sponsorIds, accessToken), igUserId, accessToken, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(string? Id, PublishResult? Failure)> CreateRawContainerAsync(
        Dictionary<string, object?> body,
        string igUserId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        try
        {
            using var createRequest = new HttpRequestMessage(HttpMethod.Post, $"/{ApiVersion}/{igUserId}/media")
            {
                Content = JsonContent.Create(body)
            };

            var createResponse = await GraphHttp.SendAsync(_httpClient, createRequest, _options.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (!createResponse.IsSuccessStatusCode)
            {
                // Creating a container publishes nothing, so a repeat is safe even after a 5xx.
                return (null, FacebookGraphErrors.ToInstagramFailure(
                    createResponse.StatusCode, createResponse.Body, createResponse.Headers, serverErrorRetryable: true, accessToken));
            }

            var container = System.Text.Json.JsonSerializer.Deserialize<MediaContainerResponse>(createResponse.Body);
            return container?.Id is { Length: > 0 } id && GraphNumericId.IsValid(id)
                ? (id, null)
                : (null, PublishResult.Failure("invalid_create_response", "Instagram did not return a valid media container id."));
        }
        catch (GraphTimeoutException)
        {
            // Creating a container publishes nothing, so a retry at worst leaves an unused container behind.
            return (null, PublishFailures.Transport(
                "The Instagram container request timed out; retry the publish.", retryable: true, code: "request_timeout"));
        }
        catch (HttpRequestException exception)
        {
            return (null, PublishFailures.Transport(Safe(exception.Message, accessToken), retryable: true));
        }
    }

    private static Dictionary<string, object?> BuildCarouselChildBody(InstagramMediaItem media, string accessToken)
    {
        var body = new Dictionary<string, object?>
        {
            [media.IsVideo ? "video_url" : "image_url"] = media.PublicUrl,
            ["is_carousel_item"] = true,
            ["access_token"] = accessToken
        };

        if (media.IsVideo)
        {
            body["media_type"] = "VIDEO";
        }

        return body;
    }

    private static Dictionary<string, object?> BuildCarouselContainerBody(
        PublishableContent content,
        IReadOnlyList<string> childIds,
        IReadOnlyList<string> sponsorIds,
        string accessToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["media_type"] = "CAROUSEL",
            ["children"] = string.Join(',', childIds),
            ["caption"] = content.Caption,
            ["access_token"] = accessToken
        };

        if (PlatformMetadataReader.GetBool(content.PlatformMetadata, PlatformMetadataKeys.Instagram.IsAiGenerated) is { } isAi)
        {
            body["is_ai_generated"] = isAi;
        }

        if (PlatformMetadataReader.GetBool(content.PlatformMetadata, PlatformMetadataKeys.Instagram.PaidPartnership) is { } paid)
        {
            body["is_paid_partnership"] = paid;
        }

        if (sponsorIds.Count > 0)
        {
            body["branded_content_sponsor_ids"] = sponsorIds;
        }

        return body;
    }

    private static Dictionary<string, object?> BuildContainerBody(
        PublishableContent content,
        string mediaUrl,
        bool isVideo,
        string? coverUrl,
        IReadOnlyList<string> sponsorIds,
        string accessToken)
    {
        var metadata = content.PlatformMetadata;
        var body = new Dictionary<string, object?>();
        if (isVideo)
        {
            body["video_url"] = mediaUrl;
            body["media_type"] = "REELS";
        }
        else
        {
            body["image_url"] = mediaUrl;
        }

        body["caption"] = content.Caption;
        body["access_token"] = accessToken;

        if (PlatformMetadataReader.GetBool(metadata, PlatformMetadataKeys.Instagram.IsAiGenerated) is { } isAi)
        {
            body["is_ai_generated"] = isAi;
        }

        if (isVideo)
        {
            if (PlatformMetadataReader.GetBool(metadata, PlatformMetadataKeys.Instagram.ShareToFeed) is { } shareToFeed)
            {
                body["share_to_feed"] = shareToFeed;
            }

            if (!string.IsNullOrWhiteSpace(coverUrl))
            {
                body["cover_url"] = coverUrl;
            }
        }

        if (PlatformMetadataReader.GetBool(metadata, PlatformMetadataKeys.Instagram.PaidPartnership) is { } paid)
        {
            body["is_paid_partnership"] = paid;
        }

        if (sponsorIds.Count > 0)
        {
            body["branded_content_sponsor_ids"] = sponsorIds;
        }

        return body;
    }

    /// <summary>
    /// Polls the container until Instagram reports it as <c>FINISHED</c>. Returns null to continue, a permanent
    /// failure for <c>ERROR</c> or <c>EXPIRED</c> and for a container that is already <c>PUBLISHED</c>, and a retryable
    /// failure when the attempts run out or a status read fails in a way a later read may not.
    /// </summary>
    private async Task<PublishResult?> WaitForContainerAsync(
        string creationId, string accessToken, CancellationToken cancellationToken)
    {
        var attempts = Math.Max(1, _options.ContainerPollAttempts);
        var interval = TimeSpan.FromSeconds(Math.Max(0, _options.ContainerPollIntervalSeconds));
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }

            string? status;
            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get, $"/{ApiVersion}/{creationId}?fields=status_code");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
                var response = await GraphHttp.SendAsync(_httpClient, request, _options.RequestTimeoutSeconds, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return FacebookGraphErrors.ToInstagramFailure(
                        response.StatusCode, response.Body, response.Headers, serverErrorRetryable: true, accessToken);
                }

                status = System.Text.Json.JsonSerializer.Deserialize<ContainerStatusResponse>(response.Body)?.StatusCode;
            }
            catch (GraphTimeoutException)
            {
                return PublishFailures.Transport(
                    "The Instagram container status request timed out; retry the publish.", retryable: true, code: "request_timeout");
            }
            catch (HttpRequestException exception)
            {
                return PublishFailures.Transport(Safe(exception.Message, accessToken), retryable: true);
            }
            catch (System.Text.Json.JsonException)
            {
                return PublishResult.Failure("invalid_status_response", "Instagram returned an unreadable container status.");
            }

            switch (status)
            {
                case "FINISHED":
                    return null;
                case "PUBLISHED":
                    // A previous attempt already published this container (its outcome was unknown), so publishing again
                    // is refused here instead of being left to the provider.
                    return PublishResult.Failure(
                        InstagramErrorCodes.ContainerAlreadyPublished,
                        "Instagram reports the media container as already published; the media is on the account. Do not publish again.");
                case "ERROR":
                case "EXPIRED":
                    return PublishResult.Failure(
                        "container_error", $"Instagram reported the media container as {status}; it cannot be published.");
            }
        }

        return PublishResult.Failure(
            "container_not_ready",
            "Instagram has not finished processing the media container yet; retry the publish later.",
            retryable: true);
    }

    private static string Safe(string value, string accessToken)
        => FacebookGraphErrors.Bound(FacebookGraphErrors.Redact(value, accessToken));

    private sealed record ContainerStatusResponse([property: JsonPropertyName("status_code")] string? StatusCode);

    private sealed record MediaContainerResponse([property: JsonPropertyName("id")] string? Id);
}
