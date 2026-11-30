using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;

namespace Lari.AI.Social.TikTok.Infrastructure;

/// <summary>
/// Maps TikTok Content Posting API errors to the channel failure model. A TikTok error code that is part of
/// the documented set keeps its own (stable) code and carries a fixed <see cref="PublishResult.Retryable"/>
/// decision; anything else is classified by HTTP status. Descriptions are bounded and stripped of control
/// characters, and never include request or upload URLs.
/// </summary>
internal static partial class TikTokErrorMapper
{
    /// <summary>The code used when the provider sends a code that is not a short plain identifier.</summary>
    public const string UnknownErrorCode = "unknown_error";

    /// <summary>The code of a failure whose request may have reached TikTok before it timed out or broke.</summary>
    public const string OutcomeUnknownCode = "tiktok_outcome_unknown";

    /// <summary>The code of a response larger than the bound the client reads.</summary>
    public const string ResponseTooLargeCode = "response_too_large";

    private const int MaxDescriptionLength = 500;

    private static readonly Dictionary<string, (bool Retryable, string Description)> Known =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["access_token_invalid"] = (false, "The TikTok access token is invalid or expired; the account must reconnect."),
            ["scope_not_authorized"] = (false, "The TikTok access token lacks the required publishing scope."),
            ["scope_permission_missed"] = (false, "The TikTok access token lacks the required publishing scope."),
            ["unaudited_client_can_only_post_to_private_accounts"] = (false,
                "The TikTok app is not audited, so it can only post to private accounts (SELF_ONLY)."),
            ["url_ownership_unverified"] = (false, "TikTok could not verify ownership of the media URL domain."),
            ["rate_limit_exceeded"] = (true, "TikTok rate limit exceeded; retry later."),
            ["spam_risk_too_many_posts"] = (false, "TikTok blocked the post: daily posting limit reached for this account."),
            ["spam_risk_user_banned_from_posting"] = (false, "TikTok blocked the post: this account is banned from posting."),
            ["spam_risk_text"] = (false, "TikTok blocked the post: the caption was flagged as spam."),
            ["spam_risk"] = (false, "TikTok blocked the post as a spam risk."),
            ["reached_active_user_cap"] = (false, "The TikTok app reached its daily active publisher cap."),
            ["privacy_level_option_mismatch"] = (false, "The privacy level is not allowed for this creator."),
            ["invalid_param"] = (false, "TikTok rejected a request parameter."),
            ["invalid_file_upload"] = (false, "TikTok rejected the video upload."),
            ["file_format_check_failed"] = (false, "TikTok rejected the video file format."),
            ["duration_check_failed"] = (false, "TikTok rejected the video duration."),
            ["frame_rate_check_failed"] = (false, "TikTok rejected the video frame rate."),
            ["picture_size_check_failed"] = (false, "TikTok rejected the video picture size."),
            ["internal"] = (true, "TikTok reported a temporary internal error."),
            ["internal_error"] = (true, "TikTok reported a temporary internal error."),
        };

    /// <summary>
    /// Maps a failed init response. The body is inspected first (TikTok returns its error envelope on
    /// non-2xx statuses too); the HTTP status is the fallback.
    /// </summary>
    public static PublishResult FromResponse(
        HttpStatusCode status, string body, string? accessToken = null, HttpResponseHeaders? headers = null)
    {
        var (code, message) = ReadError(body);
        return code is not null ? FromCode(code, message, accessToken, status, headers) : FromStatus(status, body, accessToken, headers);
    }

    /// <summary>Maps an error code found in a response envelope.</summary>
    public static PublishResult FromCode(
        string code, string? message, string? accessToken = null, HttpStatusCode? status = null, HttpResponseHeaders? headers = null)
    {
        var normalized = code.Trim().ToLowerInvariant();
        if (!SafeCode().IsMatch(normalized))
        {
            // The code is provider-supplied text: it is never copied into the failure unless it is a short identifier.
            return Build(UnknownErrorCode, Describe(message, accessToken, "TikTok rejected the publish request."), false, null, status, headers);
        }

        if (Known.TryGetValue(normalized, out var known))
        {
            return Build(normalized, Describe(message, accessToken, known.Description), known.Retryable, KindOfCode(normalized), status, headers);
        }

        if (normalized.StartsWith("spam_risk", StringComparison.Ordinal))
        {
            var spam = Known["spam_risk"];
            return Build(normalized, Describe(message, accessToken, spam.Description), spam.Retryable, KindOfCode(normalized), status, headers);
        }

        return Build(normalized, Describe(message, accessToken, "TikTok rejected the publish request."), false, null, status, headers);
    }

    /// <summary>Maps a status with no usable error envelope; 408, 429 and 5xx are retryable.</summary>
    public static PublishResult FromStatus(
        HttpStatusCode status, string body, string? accessToken = null, HttpResponseHeaders? headers = null)
        => PublishFailures.FromHttp(status, Sanitize(body, accessToken), headers, serverErrorRetryable: true);

    /// <summary>The uniform kind of a documented TikTok code, or null when the code says nothing beyond the status.</summary>
    private static string? KindOfCode(string code) => code switch
    {
        "access_token_invalid" => PublishErrorKinds.Unauthorized,
        "scope_not_authorized" or "scope_permission_missed" or "unaudited_client_can_only_post_to_private_accounts"
            or "url_ownership_unverified" or "reached_active_user_cap" => PublishErrorKinds.Forbidden,
        "rate_limit_exceeded" => PublishErrorKinds.RateLimited,
        "internal" or "internal_error" => PublishErrorKinds.ServerError,
        _ when code.StartsWith("spam_risk", StringComparison.Ordinal) => PublishErrorKinds.Forbidden,
        "invalid_param" or "invalid_file_upload" or "file_format_check_failed" or "duration_check_failed"
            or "frame_rate_check_failed" or "picture_size_check_failed" or "privacy_level_option_mismatch" => PublishErrorKinds.InvalidRequest,
        _ => null
    };

    // A code the table does not give a kind falls back to the kind of the HTTP status, or invalid_request without one.
    private static PublishResult Build(
        string code, string description, bool retryable, string? kind, HttpStatusCode? status, HttpResponseHeaders? headers)
        => PublishResult.Failure(
            code,
            description,
            retryable,
            kind ?? (status is { } s ? PublishFailures.KindForStatus((int)s) : PublishErrorKinds.InvalidRequest),
            PublishFailures.ReadRetryAfter(headers),
            status is { } code2 ? (int)code2 : null);

    /// <summary>True when the failure happened before the request could have reached the server.</summary>
    public static bool RequestNeverSent(HttpRequestException exception)
        => exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError
            || exception.InnerException is SocketException
            {
                SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.NetworkUnreachable
                    or SocketError.HostUnreachable
            };

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex SafeCode();

    public static bool IsTransient(HttpStatusCode status)
        => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    public static string Sanitize(string? value, string? accessToken = null)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        value = OutboundHttp.Redact(value, accessToken);
        var cleaned = new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return cleaned.Length <= MaxDescriptionLength ? cleaned : cleaned[..MaxDescriptionLength];
    }

    private static string Describe(string? message, string? accessToken, string fallback)
        => Sanitize(message, accessToken) is { Length: > 0 } clean ? clean : fallback;

    private static (string? Code, string? Message) ReadError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                && code.GetString() is { Length: > 0 } value
                && !string.Equals(value, "ok", StringComparison.OrdinalIgnoreCase))
            {
                var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()
                    : null;
                return (value, message);
            }
        }
        catch (JsonException)
        {
        }

        return (null, null);
    }
}
