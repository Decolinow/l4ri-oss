using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.Threads.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.Threads.Infrastructure;

/// <summary>Reads a Threads post with <c>GET /v1.0/{id}?fields=id,permalink</c> for reconciliation. Problems are returned as snapshots.</summary>
/// <param name="httpClient">Client pointed at the Threads API base address.</param>
/// <param name="options">Source of the host token and request timeout.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token.</param>
public sealed class ThreadsPublishingStatusAdapter(
    HttpClient httpClient,
    IOptions<ThreadsOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingStatusAdapter
{
    /// <summary>The single network <c>threads</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "threads" };

    /// <summary>200 is <c>Published</c>, 404 is <c>NotFound</c>, anything else is <c>Unknown</c>.</summary>
    /// <param name="request">The post to reconcile; <c>ExternalPostId</c> is the numeric post id.</param>
    /// <param name="cancellationToken">Token to cancel the lookup.</param>
    /// <returns>The observed status.</returns>
    public async Task<PublishingStatusSnapshot> GetStatusAsync(PublishingStatusRequest request, CancellationToken cancellationToken = default)
    {
        var accessToken = options.Value.AccessToken;
        if (PlatformMetadataReader.HasAccountKey(request.PlatformMetadata))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, request.TenantId, request.Network, request.PlatformMetadata, cancellationToken).ConfigureAwait(false);
            if (credential is null)
            {
                return PublishingStatusSnapshot.Unknown(
                    "channel_account_not_authorized", "The selected Threads account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return PublishingStatusSnapshot.Unknown("provider_not_configured", "Threads access token is not configured.");
        }

        if (!ThreadsId.IsValid(request.ExternalPostId))
        {
            return PublishingStatusSnapshot.Unknown(ThreadsErrorCodes.InvalidPostId, "The Threads post id is not numeric.");
        }

        using var message = new HttpRequestMessage(HttpMethod.Get, $"/v1.0/{request.ExternalPostId}?fields=id,permalink");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            var response = await OutboundHttp.SendAsync(httpClient, message, options.Value.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.OK => new(PublishingRemoteStatus.Published, DateTimeOffset.UtcNow, PermalinkUrl: Permalink(response.Body)),
                HttpStatusCode.NotFound => new(PublishingRemoteStatus.NotFound, DateTimeOffset.UtcNow, "not_found", "Threads post was not found."),
                _ => PublishingStatusSnapshot.Unknown(((int)response.StatusCode).ToString(), "Threads status lookup failed.")
            };
        }
        catch (OutboundHttpTimeoutException)
        {
            return PublishingStatusSnapshot.Unknown("request_timeout", "The Threads status request timed out.");
        }
        catch (HttpRequestException exception)
        {
            return PublishingStatusSnapshot.Unknown("transport_error", OutboundHttp.SafeText(exception.Message, accessToken));
        }
    }

    private static string? Permalink(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("permalink", out var value)
                && value.ValueKind == JsonValueKind.String
                && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var url)
                && url.Scheme == Uri.UriSchemeHttps
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
