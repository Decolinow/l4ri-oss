using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>
/// A provider error reduced to sanitized, bounded facts: HTTP status, <c>error.type</c>,
/// <c>error.details.error_code</c>, the message, and the request id. The message and the body never
/// reach <see cref="Exception.Message"/>; the sanitized values travel in <see cref="Exception.Data"/>.
/// Documented shapes: https://platform.claude.com/docs/en/api/errors and
/// https://platform.claude.com/docs/en/api/rate-limits.
/// </summary>
internal sealed partial record AnthropicErrorInfo(
    int? HttpStatus,
    string? Type,
    string? Code,
    string? Message,
    string? RequestId,
    TimeSpan? RetryAfter)
{
    /// <summary>The error body is read up to this many bytes; the rest is ignored.</summary>
    public const int MaxBodyBytes = 16 * 1024;

    public const string SpendLimitCode = "enforced_spend_limit_reached";

    /// <summary>Reads the bounded error body and the <c>request-id</c> / <c>retry-after</c> headers.</summary>
    public static async Task<AnthropicErrorInfo> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var headerRequestId = response.Headers.TryGetValues("request-id", out var ids) ? ids.FirstOrDefault() : null;
        string? type = null, code = null, message = null, bodyRequestId = null;
        var body = await ReadBoundedAsync(response, cancellationToken);
        if (body.Length > 0)
        {
            try
            {
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    bodyRequestId = Text(root, "request_id");
                    if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                    {
                        type = Text(error, "type");
                        message = Text(error, "message");
                        if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
                            code = Text(details, "error_code");
                    }
                }
            }
            catch (JsonException)
            {
                // A body that is not the documented JSON keeps the status-only error.
            }
        }
        return Create(status, type, code, message, headerRequestId ?? bodyRequestId, GetRetryAfter(response));
    }

    /// <summary>Reads an <c>error</c> streaming event.</summary>
    public static AnthropicErrorInfo FromStreamEvent(JsonElement item)
    {
        string? type = null, code = null, message = null;
        if (item.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            type = Text(error, "type");
            message = Text(error, "message");
            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
                code = Text(details, "error_code");
        }
        return Create(null, type, code, message, Text(item, "request_id"), null);
    }

    /// <summary>
    /// Maps to a <see cref="LariException"/>. The provider text reaches <see cref="Exception.Message"/> only for a
    /// rejected request (400/422 <c>invalid_request_error</c>), where it names the offending field and is the only
    /// way to diagnose the request; it is sanitized, bounded and has API keys masked. Other errors keep a
    /// status-only message and carry the text in <see cref="Exception.Data"/>.
    /// </summary>
    public LariException ToException(string? model = null)
    {
        var (category, localCode) = Classify(HttpStatus, Type, Code, Message);
        var text = new StringBuilder(HttpStatus is { } status ? $"Anthropic API returned HTTP {status}" : "Anthropic returned a stream error");
        if (Type is not null) text.Append(" (").Append(Type).Append(')');
        if (RequestId is not null) text.Append(", request id ").Append(RequestId);
        text.Append('.');
        var unknownModel = localCode == "model_not_found";
        if (unknownModel && !string.IsNullOrWhiteSpace(model))
            text.Append(" Anthropic does not know the model '").Append(model).Append("'.");
        if (Message is not null && category is LariErrorCategory.InvalidRequest or LariErrorCategory.ContextLimitExceeded
            && (HttpStatus is 400 or 422 || Type == "invalid_request_error"))
            text.Append(" Anthropic said: ").Append(Message);
        var error = unknownModel
            ? new LariException(category, text.ToString()) { RetryAfter = RetryAfter, IsRetryable = false }
            : new LariException(category, text.ToString()) { RetryAfter = RetryAfter };
        if (HttpStatus is { } code) error.Data["anthropic.http_status"] = code;
        if (RequestId is not null) error.Data["anthropic.request_id"] = RequestId;
        if (Type is not null) error.Data["anthropic.error_type"] = Type;
        var errorCode = localCode ?? Code;
        if (errorCode is not null) error.Data["anthropic.error_code"] = errorCode;
        if (Message is not null) error.Data["anthropic.error_message"] = Message;
        return error;
    }

    /// <summary>
    /// The mapping table of Anthropic error statuses and types. Either status or type may be unknown (stream errors have no status).
    /// Returns the category and, for conditions callers branch on, a short local error code.
    /// </summary>
    internal static (LariErrorCategory Category, string? Code) Classify(int? status, string? type, string? code, string? message)
    {
        var text = message?.ToLowerInvariant() ?? string.Empty;
        if (code == SpendLimitCode) return (LariErrorCategory.ProviderQuotaExceeded, null);
        if (status == 402 || type == "billing_error") return (LariErrorCategory.ProviderQuotaExceeded, null);
        if (status is 400 or 422 || type == "invalid_request_error")
        {
            // The exact wording of the user-set spend limit is unverified; match the two phrasings the docs use.
            if (type == "invalid_request_error"
                && (text.Contains("spend limit", StringComparison.Ordinal) || text.Contains("usage limit", StringComparison.Ordinal)))
                return (LariErrorCategory.ProviderQuotaExceeded, null);
            if (text.Contains("tool_choice", StringComparison.Ordinal) && text.Contains("not supported", StringComparison.Ordinal))
                return (LariErrorCategory.InvalidRequest, "forced_tool_choice_unsupported");
            if (text.Contains("thinking", StringComparison.Ordinal) && text.Contains("not supported", StringComparison.Ordinal))
                return (LariErrorCategory.InvalidRequest, "thinking_type_unsupported");
            return ContextOverflowMessage.Matches(message)
                ? (LariErrorCategory.ContextLimitExceeded, null)
                : (LariErrorCategory.InvalidRequest, null);
        }
        if (status == 429 || type == "rate_limit_error") return (LariErrorCategory.RateLimited, null);
        if (status is 401 or 403 || type is "authentication_error" or "permission_error") return (LariErrorCategory.Unauthorized, null);
        if (status == 404 || type == "not_found_error") return (LariErrorCategory.ModelUnavailable, "model_not_found");
        if (status == 413 || type == "request_too_large") return (LariErrorCategory.ContextLimitExceeded, null);
        if (status is 500 or 502 or 503 or 504 or 408 or 529 || type is "api_error" or "overloaded_error" or "timeout_error")
            return (LariErrorCategory.ModelUnavailable, null);
        return (LariErrorCategory.ProviderError, null);
    }

    private static AnthropicErrorInfo Create(int? status, string? type, string? code, string? message, string? requestId, TimeSpan? retryAfter)
        => new(
            status,
            type is not null && Identifier().IsMatch(type) ? type : null,
            code is not null && Identifier().IsMatch(code) ? code : null,
            Sanitize(message),
            requestId is not null && RequestIdPattern().IsMatch(requestId) ? requestId : null,
            retryAfter);

    private static string? Sanitize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        // Control, format (bidi, zero width) and separator characters are dropped; keys, bearer values and long token-like runs are masked.
        var visible = new string(message.Where(c => !char.IsControl(c)
            && char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)).ToArray());
        var clean = BearerPattern().Replace(ApiKeyPattern().Replace(visible, "[redacted]"), "Bearer [redacted]").Trim();
        if (clean.Length == 0) return null;
        return clean.Length <= 300 ? clean : clean[..300];
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[MaxBodyBytes];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
                if (read == 0) break;
                total += read;
            }
            return buffer[..total];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (retryAfter?.Date is { } date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }
        return null;
    }

    [GeneratedRegex("sk-ant-[A-Za-z0-9_-]+")]
    private static partial Regex ApiKeyPattern();

    [GeneratedRegex(@"Bearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerPattern();

    [GeneratedRegex("^[a-z_]{1,64}$")]
    private static partial Regex Identifier();

    [GeneratedRegex("^req_[A-Za-z0-9_-]{4,64}$")]
    private static partial Regex RequestIdPattern();
}
