using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>
/// Reconciles a Facebook Page publish. <c>facebook.format</c> in <see cref="PublishingStatusRequest.PlatformMetadata"/>
/// picks the endpoint: a Reel reads <c>GET /{video_id}?fields=status</c> (<c>video_status</c>:
/// <c>ready</c>, <c>error</c>, <c>expired</c> or still receiving or processing), every other format (and no format)
/// reads the post (<c>is_published</c>, <c>scheduled_publish_time</c>, <c>permalink_url</c>). A failed lookup is mapped to
/// the stable codes of <see cref="FacebookErrorCodes"/>. The Reel permalink is not requested: whether the video node
/// exposes one is not confirmed, so a Reel snapshot has no permalink.
/// </summary>
public sealed class MetaPublishingStatusAdapter(
    HttpClient httpClient,
    IOptions<MetaOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingStatusAdapter
{
    /// <summary>The single network <c>facebook</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "facebook" };

    /// <summary>Reads the remote state of a Page post or Reel.</summary>
    /// <remarks>
    /// An invalid <c>facebook.format</c> value, a missing credential, no access token or an invalid API version is <c>Unknown</c> with a stable code and no request is sent. HTTP 404 is <c>NotFound</c>; HTTP 401 and 403 are <c>Unknown</c> with the HTTP status as <c>ErrorCode</c> (the answer is about the credential, not the post); other failed lookups are mapped through <see cref="FacebookErrorCodes"/>;
    /// transport and JSON errors are <c>Unknown</c>. The request uses the HTTP client's own 15 second timeout, not <c>MetaOptions.RequestTimeoutSeconds</c>.
    /// </remarks>
    /// <param name="request">The post to reconcile; <c>ExternalPostId</c> is the post id or the Reel <c>video_id</c>.</param>
    /// <param name="cancellationToken">Token to cancel the lookup.</param>
    /// <returns>The observed status.</returns>
    public async Task<PublishingStatusSnapshot> GetStatusAsync(
        PublishingStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        // Only the format matters for a lookup; the link and the mode were checked when the content was published.
        var validation = FacebookMetadataValidator.Instance.Validate(request.PlatformMetadata);
        if (validation.Issues.FirstOrDefault(i => i.Code == FacebookMetadataErrorCodes.InvalidFacebookFormat) is { } issue)
        {
            return PublishingStatusSnapshot.Unknown(issue.Code, issue.Message);
        }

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
                    "The selected Facebook account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return PublishingStatusSnapshot.Unknown("provider_not_configured", "Meta access token is not configured.");
        }

        var apiVersion = GraphApiVersion.Normalize(options.Value.ApiVersion);
        if (apiVersion is null)
        {
            return PublishingStatusSnapshot.Unknown(
                "invalid_api_version", "The configured Graph API version is not valid; use a value such as v27.0.");
        }

        var isReel = FacebookPublishMetadata.Read(request.PlatformMetadata).Format == PlatformMetadataKeys.Facebook.FormatReel;
        var fields = isReel ? "status" : "id,is_published,permalink_url,scheduled_publish_time";
        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/{apiVersion}/{Uri.EscapeDataString(request.ExternalPostId)}?fields={fields}");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            using var response = await httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return FailedLookup(response.StatusCode, errorBody, accessToken);
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return isReel ? ReelSnapshot(document.RootElement) : PostSnapshot(document.RootElement);
        }
        catch (HttpRequestException exception)
        {
            return PublishingStatusSnapshot.Unknown("transport_error", FacebookGraphErrors.ExceptionText(exception, accessToken));
        }
        catch (JsonException exception)
        {
            return PublishingStatusSnapshot.Unknown(
                "invalid_provider_response", FacebookGraphErrors.ExceptionText(exception, accessToken));
        }
    }

    private static PublishingStatusSnapshot FailedLookup(HttpStatusCode status, string body, string accessToken)
    {
        if (status == HttpStatusCode.NotFound)
        {
            return new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "not_found", "Facebook post was not found.");
        }

        // A refused credential (HTTP 401 or 403) says nothing about the post, so it is Unknown with the status as the
        // code, as for the X, LinkedIn and Instagram adapters.
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return PublishingStatusSnapshot.Unknown(((int)status).ToString(), "Meta rejected the status credential.");
        }

        var mapped = FacebookGraphErrors.Map(body, accessToken);
        return mapped.Code switch
        {
            // A Graph error code that rejects the token or the permission on another status (such as 400) is a definite
            // answer about this lookup, not about the post.
            FacebookErrorCodes.TokenInvalid or FacebookErrorCodes.PermissionMissing
                => new(PublishingRemoteStatus.Failed, DateTimeOffset.UtcNow, mapped.Code, mapped.Text),
            not null => PublishingStatusSnapshot.Unknown(mapped.Code, mapped.Text),
            _ => PublishingStatusSnapshot.Unknown(((int)status).ToString(), mapped.Text),
        };
    }

    private static PublishingStatusSnapshot PostSnapshot(JsonElement root)
    {
        var isPublished = root.TryGetProperty("is_published", out var published) && published.ValueKind == JsonValueKind.True;
        var permalink = ReadString(root, "permalink_url");
        if (isPublished)
        {
            return new(PublishingRemoteStatus.Published, DateTimeOffset.UtcNow, PermalinkUrl: permalink);
        }

        return ReadScheduledTime(root) is { } scheduledFor
            ? new(
                PublishingRemoteStatus.Processing,
                DateTimeOffset.UtcNow,
                "scheduled",
                $"Facebook has the post scheduled for {scheduledFor.ToString("O", CultureInfo.InvariantCulture)}.")
            : new(PublishingRemoteStatus.Processing, DateTimeOffset.UtcNow, "processing", "Meta has not marked the post as published yet.");
    }

    private static PublishingStatusSnapshot ReelSnapshot(JsonElement root)
    {
        if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object)
        {
            return PublishingStatusSnapshot.Unknown("invalid_provider_response", "Facebook returned no status for the Reel.");
        }

        var videoStatus = ReadString(status, "video_status");
        switch (videoStatus)
        {
            case "error":
                return new(
                    PublishingRemoteStatus.Failed, DateTimeOffset.UtcNow,
                    FacebookErrorCodes.ProcessingFailed, "Facebook reported the Reel as error; it cannot be published.");
            case "expired":
                return new(
                    PublishingRemoteStatus.Failed, DateTimeOffset.UtcNow,
                    FacebookErrorCodes.UploadFailed, "The Reel upload session expired before the Reel was finished.");
            case "ready":
                // A finished Reel in DRAFT state is also "ready" as a video: when the publishing phase is reported and is
                // not complete, the Reel is not public yet. Unvalidated live.
                var publishing = status.TryGetProperty("publishing_phase", out var phase) && phase.ValueKind == JsonValueKind.Object
                    ? ReadString(phase, "status")
                    : null;
                return publishing is not null && publishing is not ("complete" or "published")
                    ? new(PublishingRemoteStatus.Processing, DateTimeOffset.UtcNow, "not_published", "The Reel is ready but not published.")
                    : new(PublishingRemoteStatus.Published, DateTimeOffset.UtcNow);
            case null:
                return PublishingStatusSnapshot.Unknown("invalid_provider_response", "Facebook returned no video status for the Reel.");
            default:
                return new(
                    PublishingRemoteStatus.Processing, DateTimeOffset.UtcNow, "processing",
                    "Facebook is still receiving or processing the Reel.");
        }
    }

    private static DateTimeOffset? ReadScheduledTime(JsonElement root)
    {
        if (!root.TryGetProperty("scheduled_publish_time", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) && seconds > 0)
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : null;
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
