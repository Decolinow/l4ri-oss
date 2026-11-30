using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.GoogleGemini.Exceptions;

namespace Lari.AI.Providers.GoogleGemini.Chat;

/// <summary>Translates the module's <see cref="GeminiException"/> into the <see cref="LariException"/> every chat client of the framework throws.</summary>
internal static class GeminiChatErrors
{
    /// <summary>Key of <see cref="Exception.Data"/> carrying the stable <see cref="GeminiErrorCodes"/> value.</summary>
    public const string CodeKey = "gemini.error_code";

    public static LariException ToLari(GeminiException error)
    {
        var category = error.Category switch
        {
            GeminiErrorCategory.QuotaRejected => LariErrorCategory.RateLimited,
            GeminiErrorCategory.Unavailable => LariErrorCategory.ModelUnavailable,
            GeminiErrorCategory.NotFound => LariErrorCategory.ModelUnavailable,
            GeminiErrorCategory.Unauthorized => LariErrorCategory.Unauthorized,
            // PolicyDenied is the framework's own policy engine; a provider refusal is an invalid request, like the other providers.
            GeminiErrorCategory.SafetyBlocked => LariErrorCategory.InvalidRequest,
            GeminiErrorCategory.InvalidRequest when IsContextLimit(error) => LariErrorCategory.ContextLimitExceeded,
            GeminiErrorCategory.InvalidRequest => LariErrorCategory.InvalidRequest,
            _ => LariErrorCategory.ProviderError
        };
        var result = new LariException(category, error.Message, error) { RetryAfter = error.RetryAfter };
        result.Data[CodeKey] = error.Code;
        if (error.StatusCode is { } status)
        {
            result.Data["gemini.http_status"] = (int)status;
        }

        return result;
    }

    private static bool IsContextLimit(GeminiException error)
        => error.StatusCode == System.Net.HttpStatusCode.RequestEntityTooLarge
            || error.Message.Contains("token count", StringComparison.OrdinalIgnoreCase)
            || error.Message.Contains("exceeds the maximum number of tokens", StringComparison.OrdinalIgnoreCase)
            || error.Message.Contains("context window", StringComparison.OrdinalIgnoreCase);

    public static LariException Timeout(string what, Exception? inner = null)
    {
        var error = inner is null
            ? new LariException(LariErrorCategory.ModelUnavailable, what)
            : new LariException(LariErrorCategory.ModelUnavailable, what, inner);
        error.Data[CodeKey] = GeminiErrorCodes.OutcomeUnknown;
        return error;
    }
}
