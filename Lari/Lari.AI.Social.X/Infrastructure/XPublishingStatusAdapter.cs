using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.X.Configuration;
using Microsoft.Extensions.Options;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.X.Infrastructure;

/// <summary>Reads the state of an X post with <c>GET /2/tweets/{id}</c> for reconciliation. Provider and transport problems are returned as snapshots, not thrown.</summary>
/// <param name="httpClient">Client pointed at the X API base address.</param>
/// <param name="options">Source of the host bearer token and the request timeout.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token.</param>
public sealed class XPublishingStatusAdapter(
    HttpClient httpClient,
    IOptions<XOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingStatusAdapter
{
    /// <summary>The single network <c>x</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "x" };

    /// <summary>Looks the post up by id.</summary>
    /// <remarks>
    /// HTTP 200 maps to <c>Published</c>, 404 to <c>NotFound</c>, and any other status, a timeout or a transport error to <c>Unknown</c>. A 401 or 403 is <c>Unknown</c> too, with the status as its code: the credential was refused, which says nothing about the post.
    /// A non-numeric post id is <c>Unknown</c> with code <c>invalid_post_id</c> and no request is sent.
    /// </remarks>
    /// <param name="request">The post to reconcile; <c>ExternalPostId</c> is the X post id.</param>
    /// <param name="cancellationToken">Token to cancel the lookup.</param>
    /// <returns>The observed status.</returns>
    public async Task<PublishingStatusSnapshot> GetStatusAsync(
        PublishingStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        var bearerToken = options.Value.BearerToken;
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
                    "The selected X account could not provide an active publishing credential.");
            }

            bearerToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(bearerToken))
        {
            return PublishingStatusSnapshot.Unknown("provider_not_configured", "X bearer token is not configured.");
        }

        if (!XPostId.IsValid(request.ExternalPostId))
        {
            return PublishingStatusSnapshot.Unknown(XErrorCodes.InvalidPostId, "The X post id must contain only digits.");
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, $"/2/tweets/{request.ExternalPostId}");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        try
        {
            var response = await OutboundHttp.SendAsync(httpClient, httpRequest, options.Value.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.OK => new(PublishingRemoteStatus.Published, DateTimeOffset.UtcNow),
                HttpStatusCode.NotFound => new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "not_found", "X post was not found."),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => PublishingStatusSnapshot.Unknown(((int)response.StatusCode).ToString(), "X rejected the status credential."),
                _ => PublishingStatusSnapshot.Unknown(((int)response.StatusCode).ToString(), "X status lookup failed.")
            };
        }
        catch (OutboundHttpTimeoutException)
        {
            return PublishingStatusSnapshot.Unknown("request_timeout", "The X status request timed out.");
        }
        catch (HttpRequestException exception)
        {
            return PublishingStatusSnapshot.Unknown("transport_error", OutboundHttp.SafeText(exception.Message, bearerToken));
        }
    }
}
