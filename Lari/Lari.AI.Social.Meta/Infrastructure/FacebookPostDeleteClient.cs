using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Social.Application;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>
/// Deletes a Facebook Page post, scheduled post, unpublished post or Reel with
/// <c>DELETE /{version}/{post-id}</c>, the token sent as <c>Authorization: Bearer</c> and never in the URL. The call runs
/// under <see cref="MetaOptions.RequestTimeoutSeconds"/>, reads at most 256 KiB and never follows a redirect, like the
/// other Graph calls. Because <c>DELETE</c> is idempotent a timeout or a transport failure is retryable. Only HTTP 404 is
/// treated as "already gone": the error Graph returns for an object that was already deleted, and whether the Reel
/// <c>video_id</c> route is accepted, are to be confirmed in the live run. Not validated against a live Page.
/// </summary>
public sealed partial class FacebookPostDeleteClient(
    HttpClient httpClient,
    IOptions<MetaOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IFacebookPostDeleteClient
{
    private readonly MetaOptions _options = options.Value;

    /// <inheritdoc/>
    /// <remarks>
    /// Validates the id (digits and underscore, 1 to 64 characters), the API version and the credential before any request. HTTP 404 is <c>AlreadyGone</c>; <c>{"success":true}</c> is <c>Deleted</c>; <c>{"success":false}</c> is
    /// <c>facebook_delete_rejected</c>; an unrecognised success body is <c>invalid_delete_response</c>; other errors use the mapped Graph error code and retryability. A timeout or transport error is retryable.
    /// </remarks>
    public async Task<FacebookPostDeleteResult> DeletePostAsync(
        FacebookPostDeleteRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The id is placed in a Graph path: only the shape the publish returns is accepted. Widen with live evidence.
        if (request.ExternalPostId is null || !PostIdPattern().IsMatch(request.ExternalPostId))
        {
            return FacebookPostDeleteResult.Failure(
                "invalid_post_id", "The Facebook post id must be 1 to 64 characters: digits and underscore.");
        }

        var apiVersion = GraphApiVersion.Normalize(_options.ApiVersion);
        if (apiVersion is null)
        {
            return FacebookPostDeleteResult.Failure(
                "invalid_api_version", "The configured Graph API version is not valid; use a value such as v27.0.");
        }

        var accessToken = _options.AccessToken;
        if (PlatformMetadataReader.HasAccountKey(request.PlatformMetadata))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, request.TenantId, "facebook", request.PlatformMetadata, cancellationToken)
                .ConfigureAwait(false);
            if (credential is null)
            {
                return FacebookPostDeleteResult.Failure(
                    "channel_account_not_authorized",
                    "The selected Facebook account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return FacebookPostDeleteResult.Failure("provider_not_configured", "Meta access token is not configured.");
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Delete, $"/{apiVersion}/{request.ExternalPostId}");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        GraphResponse response;
        try
        {
            response = await GraphHttp.SendAsync(httpClient, httpRequest, _options.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GraphTimeoutException exception)
        {
            return FacebookPostDeleteResult.Failure(
                "request_timeout", FacebookGraphErrors.ExceptionText(exception, accessToken), retryable: true);
        }
        catch (HttpRequestException exception)
        {
            return FacebookPostDeleteResult.Failure(
                "transport_error", FacebookGraphErrors.ExceptionText(exception, accessToken), retryable: true);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return FacebookPostDeleteResult.AlreadyGone();
        }

        if (!response.IsSuccessStatusCode)
        {
            var mapped = FacebookGraphErrors.Map(response.Body, accessToken);
            return FacebookPostDeleteResult.Failure(
                mapped.Code ?? ((int)response.StatusCode).ToString(), mapped.Text, mapped.Retryable);
        }

        return ReadSuccess(response.Body);
    }

    private static FacebookPostDeleteResult ReadSuccess(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("success", out var success))
            {
                if (success.ValueKind == JsonValueKind.True)
                {
                    return FacebookPostDeleteResult.Deleted();
                }

                if (success.ValueKind == JsonValueKind.False)
                {
                    return FacebookPostDeleteResult.Failure(
                        "facebook_delete_rejected", "Facebook did not confirm that the object was deleted.");
                }
            }
        }
        catch (JsonException)
        {
            // Falls through to the invalid response below.
        }

        return FacebookPostDeleteResult.Failure(
            "invalid_delete_response", "Facebook returned a delete response that is not recognised.");
    }

    [GeneratedRegex(@"^[0-9_]{1,64}\z")]
    private static partial Regex PostIdPattern();
}
