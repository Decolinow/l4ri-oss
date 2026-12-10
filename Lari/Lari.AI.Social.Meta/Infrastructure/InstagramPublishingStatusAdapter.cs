using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>Reads the state of an Instagram media object with <c>GET /{version}/{id}?fields=id,status_code,permalink</c> for reconciliation. Provider and transport problems are returned as snapshots, not thrown.</summary>
/// <param name="httpClient">Client pointed at the Graph API base address.</param>
/// <param name="options">Source of the host token, API version and request timeout.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token.</param>
public sealed class InstagramPublishingStatusAdapter(
    HttpClient httpClient,
    IOptions<InstagramOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingStatusAdapter
{
    /// <summary>The single network <c>instagram</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "instagram" };

    /// <summary>Reads the <c>status_code</c> of the media.</summary>
    /// <remarks>
    /// <c>FINISHED</c> maps to <c>Published</c> (with the permalink when returned), <c>IN_PROGRESS</c> to <c>Processing</c>, <c>ERROR</c> to <c>Failed</c>, <c>EXPIRED</c> and HTTP 404 to <c>NotFound</c>; HTTP 401 and 403 map to <c>Unknown</c> (the credential was refused, which says nothing about the media, so the status code is kept as the code);
    /// anything else is <c>Unknown</c>. A non-numeric media id or an invalid API version is <c>Unknown</c> and no request is sent.
    /// </remarks>
    /// <param name="request">The post to reconcile; <c>ExternalPostId</c> is the Instagram media id.</param>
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
                    "The selected Instagram account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return PublishingStatusSnapshot.Unknown("provider_not_configured", "Instagram access token is not configured.");
        }

        if (!GraphNumericId.IsValid(request.ExternalPostId))
        {
            return PublishingStatusSnapshot.Unknown(InstagramErrorCodes.InvalidMediaId, "The Instagram media id must contain only digits.");
        }

        var apiVersion = GraphApiVersion.Normalize(options.Value.ApiVersion);
        if (apiVersion is null)
        {
            return PublishingStatusSnapshot.Unknown(
                "invalid_api_version", "The configured Graph API version is not valid; use a value such as v19.0.");
        }

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/{apiVersion}/{request.ExternalPostId}?fields=id,status_code,permalink");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await GraphHttp.SendAsync(httpClient, httpRequest, options.Value.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "not_found", "Instagram media was not found.");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return PublishingStatusSnapshot.Unknown(((int)response.StatusCode).ToString(), "Instagram rejected the status credential.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return PublishingStatusSnapshot.Unknown(((int)response.StatusCode).ToString(), "Instagram status lookup failed.");
            }

            using var document = JsonDocument.Parse(response.Body);
            var status = document.RootElement.TryGetProperty("status_code", out var statusCode)
                ? statusCode.GetString()?.ToUpperInvariant()
                : null;
            var permalink = document.RootElement.TryGetProperty("permalink", out var permalinkValue)
                && permalinkValue.ValueKind == JsonValueKind.String
                    ? permalinkValue.GetString()
                    : null;
            return status switch
            {
                "FINISHED" => new(PublishingRemoteStatus.Published, DateTimeOffset.UtcNow, PermalinkUrl: permalink),
                "IN_PROGRESS" => new(PublishingRemoteStatus.Processing, DateTimeOffset.UtcNow, "processing", "Instagram is still processing the media."),
                "ERROR" => new(PublishingRemoteStatus.Failed, DateTimeOffset.UtcNow, "provider_failed", "Instagram reported a media processing error."),
                "EXPIRED" => new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "expired", "Instagram media container expired."),
                _ => PublishingStatusSnapshot.Unknown("unknown_provider_status", status is null ? null : FacebookGraphErrors.Bound(status))
            };
        }
        catch (GraphTimeoutException)
        {
            return PublishingStatusSnapshot.Unknown("request_timeout", "The Instagram status request timed out.");
        }
        catch (HttpRequestException exception)
        {
            return PublishingStatusSnapshot.Unknown("transport_error", FacebookGraphErrors.ExceptionText(exception, accessToken));
        }
        catch (JsonException)
        {
            return PublishingStatusSnapshot.Unknown("invalid_provider_response", "Instagram returned an unreadable status response.");
        }
    }
}
