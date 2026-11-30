using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.YouTube.Configuration;
using Lari.AI.Social.YouTube.Ports;
using Microsoft.Extensions.Options;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.YouTube.Infrastructure;

/// <summary>
/// Video removal through the official YouTube Data API v3: <c>DELETE /youtube/v3/videos?id={videoId}</c>
/// (50 quota units). <c>DELETE</c> is idempotent, so unlike an upload a timeout or an ambiguous transport failure is
/// retryable: if the first attempt did remove the video, the retry reports <c>videoNotFound</c>, which this client maps
/// to <see cref="YouTubeVideoDeleteStatus.AlreadyGone"/>. The call runs under <c>YouTubeOptions.RequestTimeoutSeconds</c>,
/// reads at most 256 KiB, never follows a redirect (the client is registered with a no-redirect handler) and sends the
/// token only to an <c>https</c> API host without user info.
/// </summary>
public sealed class YouTubeDataApiVideoDeleteClient(
    HttpClient httpClient,
    IOptions<YouTubeOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : IYouTubeVideoDeleteClient
{
    private readonly YouTubeOptions _options = options.Value;

    /// <inheritdoc/>
    /// <remarks>
    /// Validates the video id and the https base address before any request, then calls <c>DELETE /youtube/v3/videos?id=</c>. Mapping: 2xx is <c>Deleted</c>; 404 with reason <c>videoNotFound</c> is <c>AlreadyGone</c>;
    /// 401, quota, rate limit, insufficient scope and other 403 reasons get stable codes (only the rate limit is retryable); other statuses are failures coded by the status number, retryable for 429, 500, 502, 503 and 504.
    /// A timeout or transport error is retryable.
    /// </remarks>
    public async Task<YouTubeVideoDeleteResult> DeleteVideoAsync(
        YouTubeVideoDeleteRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!YouTubeVideoId.IsValid(request.VideoId))
        {
            return YouTubeVideoDeleteResult.Failure(YouTubeErrorCodes.InvalidVideoId, "The YouTube video id is not valid.");
        }

        if (httpClient.BaseAddress is not { IsAbsoluteUri: true, Scheme: "https" } baseAddress
            || !string.IsNullOrEmpty(baseAddress.UserInfo))
        {
            return YouTubeVideoDeleteResult.Failure(
                YouTubeErrorCodes.InvalidConfiguration,
                "The YouTube API base address must be an absolute https URL without user info.");
        }

        var accessToken = _options.AccessToken;
        if (YouTubePlatformMetadata.HasSelectedAccount(request.PlatformMetadata))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, request.TenantId, "youtube", request.PlatformMetadata, cancellationToken)
                .ConfigureAwait(false);
            if (credential is null)
            {
                return YouTubeVideoDeleteResult.Failure(
                    "channel_account_not_authorized",
                    "The selected YouTube account could not provide an active credential.");
            }

            accessToken = credential.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return YouTubeVideoDeleteResult.Failure("provider_not_configured", "The YouTube adapter requires an access token.");
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Delete, $"/youtube/v3/videos?id={request.VideoId}");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await OutboundHttp.SendAsync(httpClient, httpRequest, _options.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return Map(response, accessToken);
        }
        catch (OutboundHttpTimeoutException)
        {
            return YouTubeVideoDeleteResult.Failure(
                "request_timeout",
                "The YouTube delete request timed out; deleting again is safe and reports an already removed video as such.",
                retryable: true);
        }
        catch (HttpRequestException exception)
        {
            return YouTubeVideoDeleteResult.Failure(
                "transport_error", OutboundHttp.SafeText(exception.Message, accessToken), retryable: true);
        }
    }

    private static YouTubeVideoDeleteResult Map(OutboundHttpResponse response, string accessToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return YouTubeVideoDeleteResult.Deleted();
        }

        var status = (int)response.StatusCode;
        var reasons = ReadReasons(response.Body);
        var text = OutboundHttp.SafeText(response.Body, accessToken);

        if (response.StatusCode == HttpStatusCode.NotFound && reasons.Contains("videoNotFound"))
        {
            return YouTubeVideoDeleteResult.AlreadyGone();
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return YouTubeVideoDeleteResult.Failure(YouTubeErrorCodes.Unauthorized, text);
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            if (reasons.Overlaps(["quotaExceeded", "dailyLimitExceeded"]))
            {
                return YouTubeVideoDeleteResult.Failure(YouTubeErrorCodes.QuotaExceeded, text);
            }

            if (reasons.Overlaps(["rateLimitExceeded", "userRateLimitExceeded"]))
            {
                return YouTubeVideoDeleteResult.Failure(YouTubeErrorCodes.RateLimited, text, retryable: true);
            }

            if (reasons.Contains("insufficientPermissions")
                || response.Body.Contains("ACCESS_TOKEN_SCOPE_INSUFFICIENT", StringComparison.Ordinal))
            {
                return YouTubeVideoDeleteResult.Failure(YouTubeErrorCodes.InsufficientScope, text);
            }

            return YouTubeVideoDeleteResult.Failure(YouTubeErrorCodes.Forbidden, text);
        }

        return YouTubeVideoDeleteResult.Failure(
            status.ToString(System.Globalization.CultureInfo.InvariantCulture),
            text,
            retryable: status is 429 or 500 or 502 or 503 or 504);
    }

    private static HashSet<string> ReadReasons(string body)
    {
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var envelope = JsonSerializer.Deserialize<ErrorEnvelope>(body);
            foreach (var item in envelope?.Error?.Errors ?? [])
            {
                if (!string.IsNullOrEmpty(item.Reason))
                {
                    reasons.Add(item.Reason);
                }
            }
        }
        catch (JsonException)
        {
            // A body that is not the Data API error envelope carries no reason; the status code alone decides.
        }

        return reasons;
    }

    private sealed record ErrorEnvelope([property: JsonPropertyName("error")] ErrorBody? Error);

    private sealed record ErrorBody([property: JsonPropertyName("errors")] IReadOnlyList<ErrorItem>? Errors);

    private sealed record ErrorItem([property: JsonPropertyName("reason")] string? Reason);
}
