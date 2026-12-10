using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.Ports;
using Microsoft.Extensions.Options;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.LinkedIn.Infrastructure;

/// <summary>Reads the state of a LinkedIn post with <c>GET /v2/ugcPosts/{urn}</c> for reconciliation. Provider and transport problems are returned as snapshots, not thrown.</summary>
/// <param name="httpClient">Client pointed at the LinkedIn API base address.</param>
/// <param name="options">Source of the host token, API version and request timeout.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token.</param>
public sealed class LinkedInPublishingStatusAdapter(
    HttpClient httpClient,
    IOptions<LinkedInOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingStatusAdapter
{
    /// <summary>The single network <c>linkedin</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "linkedin" };

    /// <summary>Looks the post up by its URN.</summary>
    /// <remarks>
    /// HTTP 200 maps to <c>Published</c>, 404 to <c>NotFound</c>, and any other status, a timeout or a transport error to <c>Unknown</c>. A 401 or 403 is <c>Unknown</c> too, with the status as its code: the credential was refused, which says nothing about the post.
    /// An id that is not a <c>urn:li:share</c> or <c>urn:li:ugcPost</c> URN is <c>Unknown</c> with code <c>invalid_post_id</c> and no request is sent.
    /// </remarks>
    /// <param name="request">The post to reconcile; <c>ExternalPostId</c> is the post URN.</param>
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
                    "The selected LinkedIn account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return PublishingStatusSnapshot.Unknown("provider_not_configured", "LinkedIn access token is not configured.");
        }

        if (!LinkedInPostId.IsValid(request.ExternalPostId))
        {
            return PublishingStatusSnapshot.Unknown(LinkedInErrorCodes.InvalidPostId, "The LinkedIn post id is not a post URN.");
        }

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Get, $"/v2/ugcPosts/{Uri.EscapeDataString(request.ExternalPostId)}");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        httpRequest.Headers.Add("X-Restli-Protocol-Version", "2.0.0");
        httpRequest.Headers.Add("LinkedIn-Version", options.Value.ApiVersion);

        try
        {
            var response = await OutboundHttp.SendAsync(httpClient, httpRequest, options.Value.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.OK => new(PublishingRemoteStatus.Published, DateTimeOffset.UtcNow),
                HttpStatusCode.NotFound => new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "not_found", "LinkedIn post was not found."),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => PublishingStatusSnapshot.Unknown(((int)response.StatusCode).ToString(), "LinkedIn rejected the status credential."),
                _ => PublishingStatusSnapshot.Unknown(((int)response.StatusCode).ToString(), "LinkedIn status lookup failed.")
            };
        }
        catch (OutboundHttpTimeoutException)
        {
            return PublishingStatusSnapshot.Unknown("request_timeout", "The LinkedIn status request timed out.");
        }
        catch (HttpRequestException exception)
        {
            return PublishingStatusSnapshot.Unknown("transport_error", OutboundHttp.SafeText(exception.Message, accessToken));
        }
    }
}
