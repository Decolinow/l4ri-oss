using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>The stable error codes of the Facebook Page adapter.</summary>
public static class FacebookErrorCodes
{
    /// <summary>The page token is invalid or expired. Permanent.</summary>
    public const string TokenInvalid = "facebook_token_invalid";

    /// <summary>The token lacks a permission or Page task. Permanent.</summary>
    public const string PermissionMissing = "facebook_permission_missing";

    /// <summary>A rate or usage limit was hit. Retryable.</summary>
    public const string RateLimited = "facebook_rate_limited";

    /// <summary>The video violates the Reel spec: aspect ratio (1363040), resolution (1363127), duration (1363128) or frame rate (1363129). Permanent.</summary>
    public const string VideoSpecUnsupported = "facebook_video_spec_unsupported";

    /// <summary>The upload failed (<c>OffsetInvalidError</c>, <c>PartialRequestError</c>, an expired session). Retryable unless the session expired.</summary>
    public const string UploadFailed = "facebook_upload_failed";

    /// <summary>Facebook could not process the video (<c>ProcessingFailedError</c>, status <c>error</c>). Permanent.</summary>
    public const string ProcessingFailed = "facebook_processing_failed";

    /// <summary>A required or invalid parameter (Graph code 100). Permanent.</summary>
    public const string InvalidParameter = "facebook_invalid_parameter";

    /// <summary>The Reel is still being received when the polling attempts ran out. Retryable.</summary>
    public const string ReelNotReady = "facebook_reel_not_ready";

    /// <summary>A feed or photo post timed out after the request was sent, so Facebook may have published it. Not retryable.</summary>
    public const string OutcomeUnknown = "facebook_outcome_unknown";

    /// <summary>Another attempt with the same idempotency key is opening the Reel upload session. Retryable.</summary>
    public const string ReelInProgress = "facebook_reel_in_progress";

    /// <summary>The schedule instant is not in the future. Permanent; nothing was sent.</summary>
    public const string ScheduleInPast = "facebook_schedule_in_past";

    /// <summary>The AI label was requested for a format with no documented Graph field. Permanent; nothing was sent.</summary>
    public const string AiLabelNotSupported = "facebook_ai_label_not_supported";

    /// <summary>Branded content was requested for a format with no documented Graph field. Permanent; nothing was sent.</summary>
    public const string BrandedContentNotSupported = "facebook_branded_content_not_supported";

    /// <summary>A schedule was combined with <c>facebook.publish_mode=unpublished</c>. Permanent; nothing was sent.</summary>
    public const string ScheduleConflictsWithUnpublished = "facebook_schedule_conflicts_with_unpublished";
}

/// <summary>
/// Maps a failed Graph API response to a stable code and a <c>Retryable</c> decision, and keeps secrets out of the text.
/// The codes that Meta's Page documentation lists are mapped as specified: <c>100</c>, <c>1363040</c>, <c>1363127</c>, <c>1363128</c>,
/// <c>1363129</c> and the upload errors <c>OffsetInvalidError</c>, <c>PartialRequestError</c> and
/// <c>ProcessingFailedError</c>. The numeric codes for token (190), permission (10, 200 to 299) and rate limit (4, 17, 32,
/// 613) are the general Graph API codes and are <b>not</b> confirmed for Pages. Any other response keeps
/// the HTTP status as its code, is never retryable and carries the raw text, bounded and redacted.
/// </summary>
internal static partial class FacebookGraphErrors
{
    private const int MaxRawLength = 1_000;

    /// <summary>One parsed Graph error: the stable code (null when unknown), the Facebook message and the retry decision.</summary>
    public sealed record Mapped(string? Code, bool Retryable, int? GraphCode, string Text);

    /// <summary>
    /// A publish failure for a Graph response. A documented Graph code keeps its platform code and its retry decision and
    /// gets the uniform kind (Graph answers most of these with HTTP 400); any other response takes the code, kind and
    /// retryability of its HTTP status (a 5xx is not retryable: the write may have been applied) and the raw text.
    /// </summary>
    public static PublishResult ToFailure(HttpStatusCode status, string body, HttpResponseHeaders? headers, params string?[] secrets)
    {
        var mapped = Map(body, secrets);
        if (mapped.Code is null)
        {
            return PublishFailures.FromHttp(status, mapped.Text, headers);
        }

        var number = (int)status;
        return PublishResult.Failure(
            mapped.Code, mapped.Text, mapped.Retryable, KindOfCode(mapped.Code, number), PublishFailures.ReadRetryAfter(headers), number);
    }

    /// <summary>
    /// A failure for an Instagram Graph response, which has no platform codes of its own: the code is the uniform kind.
    /// The general Graph codes for rate limiting (4, 17, 32, 613), a rejected token (190) and a missing permission
    /// (10, 200 to 299) are honoured even though Graph answers them with HTTP 400. <paramref name="serverErrorRetryable"/>
    /// says whether a repeat after a 5xx cannot publish twice.
    /// </summary>
    public static PublishResult ToInstagramFailure(
        HttpStatusCode status, string body, HttpResponseHeaders? headers, bool serverErrorRetryable, string? accessToken)
    {
        var mapped = Map(body, accessToken);
        var failure = PublishFailures.FromHttp(status, mapped.Text, headers, serverErrorRetryable);
        var kind = mapped.Code switch
        {
            FacebookErrorCodes.RateLimited => PublishErrorKinds.RateLimited,
            FacebookErrorCodes.TokenInvalid => PublishErrorKinds.Unauthorized,
            FacebookErrorCodes.PermissionMissing => PublishErrorKinds.Forbidden,
            _ => null
        };
        return kind is null
            ? failure
            : failure with { ErrorCode = kind, ErrorKind = kind, Retryable = kind == PublishErrorKinds.RateLimited };
    }

    private static string KindOfCode(string code, int status) => code switch
    {
        FacebookErrorCodes.TokenInvalid => PublishErrorKinds.Unauthorized,
        FacebookErrorCodes.PermissionMissing => PublishErrorKinds.Forbidden,
        FacebookErrorCodes.RateLimited => PublishErrorKinds.RateLimited,
        FacebookErrorCodes.InvalidParameter or FacebookErrorCodes.VideoSpecUnsupported or FacebookErrorCodes.ProcessingFailed
            => PublishErrorKinds.InvalidRequest,
        FacebookErrorCodes.UploadFailed => PublishErrorKinds.ServerError,
        _ => PublishFailures.KindForStatus(status)
    };

    public static Mapped Map(string body, params string?[] secrets)
    {
        var text = Bound(Redact(body, secrets));
        string? message = null;
        int? graphCode = null;
        string? named = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("code", out var code) && code.TryGetInt32(out var number))
                    {
                        graphCode = number;
                    }

                    message = ReadString(error, "message");
                    named ??= NamedError(ReadString(error, "type"));
                }

                if (root.TryGetProperty("debug_info", out var debug) && debug.ValueKind == JsonValueKind.Object)
                {
                    named ??= NamedError(ReadString(debug, "type"));
                    message ??= ReadString(debug, "message");
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: the raw text is still searched for a named upload error below.
        }

        named ??= NamedError(body);
        var description = message is null ? text : Bound(Redact(message, secrets));

        // The named upload errors come from the upload host and are more specific than a Graph code.
        switch (named)
        {
            case "OffsetInvalidError" or "PartialRequestError":
                return new(FacebookErrorCodes.UploadFailed, true, graphCode, WithCode(description, named));
            case "ProcessingFailedError":
                return new(FacebookErrorCodes.ProcessingFailed, false, graphCode, WithCode(description, named));
        }

        return graphCode switch
        {
            1363040 or 1363127 or 1363128 or 1363129
                => new(FacebookErrorCodes.VideoSpecUnsupported, false, graphCode, WithCode(description, graphCode)),
            100 => new(FacebookErrorCodes.InvalidParameter, false, graphCode, WithCode(description, graphCode)),
            190 => new(FacebookErrorCodes.TokenInvalid, false, graphCode, WithCode(description, graphCode)),
            10 or (>= 200 and <= 299)
                => new(FacebookErrorCodes.PermissionMissing, false, graphCode, WithCode(description, graphCode)),
            4 or 17 or 32 or 613
                => new(FacebookErrorCodes.RateLimited, true, graphCode, WithCode(description, graphCode)),
            _ => new(null, false, graphCode, text),
        };
    }

    /// <summary>Removes the given secrets and any <c>access_token</c>, <c>Bearer</c> or <c>OAuth</c> credential from the text.</summary>
    public static string Redact(string text, params string?[] secrets)
    {
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
            {
                text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
            }
        }

        text = TokenField().Replace(text, "$1[redacted]");
        return AuthHeader().Replace(text, "$1[redacted]");
    }

    public static string Bound(string value) => value.Length <= MaxRawLength ? value : value[..MaxRawLength];

    /// <summary>A failure text for an exception, without secrets and bounded.</summary>
    public static string ExceptionText(Exception exception, params string?[] secrets)
        => Bound(Redact(exception.Message, secrets));

    private static string? NamedError(string? text)
    {
        if (text is null)
        {
            return null;
        }

        foreach (var name in new[] { "OffsetInvalidError", "PartialRequestError", "ProcessingFailedError" })
        {
            if (text.Contains(name, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string WithCode(string description, object? code) => Bound($"{description} (Graph error {code})");

    [GeneratedRegex("""(access_token["']?\s*[:=]\s*["']?)[^"'&\s,}]+""", RegexOptions.IgnoreCase)]
    private static partial Regex TokenField();

    [GeneratedRegex(@"\b((?:Bearer|OAuth)\s+)[^\s""',}]+", RegexOptions.IgnoreCase)]
    private static partial Regex AuthHeader();
}

/// <summary>The stable error codes of the Instagram adapter that are not a bare HTTP status.</summary>
public static class InstagramErrorCodes
{
    /// <summary>The publish request did not complete after it was sent, so Instagram may have published the media. Not retryable.</summary>
    public const string OutcomeUnknown = "instagram_outcome_unknown";

    /// <summary>The container was already published by an earlier attempt. Not retryable.</summary>
    public const string ContainerAlreadyPublished = "instagram_container_already_published";

    /// <summary>The Instagram account id is not numeric. Not retryable.</summary>
    public const string InvalidAccountId = "invalid_ig_user_id";

    /// <summary>The media id is not numeric, so it is not placed in a Graph path.</summary>
    public const string InvalidMediaId = "invalid_media_id";
}
