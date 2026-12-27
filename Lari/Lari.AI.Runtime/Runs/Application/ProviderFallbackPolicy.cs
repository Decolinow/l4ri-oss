using System.Net;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Decides whether a failed model call may be answered by a reserve model. Only a provider that cannot be reached, is
/// overloaded, rate limits the caller or has no quota left qualifies, and so does a model that refuses to answer
/// (<see cref="IsRefusal"/>); a rejected request (validation, content filter error, context length, authentication, budget) would
/// fail the same way on any model, so it never switches.
/// </summary>
public static class ProviderFallbackPolicy
{
    /// <summary>
    /// True when <paramref name="update"/> ends the answer as a refusal that a reserve model may answer. The categories Anthropic
    /// itself never retries on another model (<c>general_harms</c>, <c>reasoning_extraction</c>) stay refused.
    /// </summary>
    public static bool IsRefusal(Microsoft.Extensions.AI.ChatResponseUpdate update) =>
        update.FinishReason == Microsoft.Extensions.AI.ChatFinishReason.ContentFilter
        && !(update.AdditionalProperties?.TryGetValue("lari.anthropic.stop_details", out var details) == true
            && details?.ToString() is "general_harms" or "reasoning_extraction");

    /// <summary>True when <paramref name="exception"/> says the provider is unavailable or at its limit.</summary>
    public static bool IsProviderUnavailable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is LariException lari)
            {
                return lari.Category is LariErrorCategory.ModelUnavailable
                    or LariErrorCategory.RateLimited
                    or LariErrorCategory.ProviderQuotaExceeded;
            }

            if (current is HttpRequestException http)
            {
                // No status: the connection itself failed. 408, 429 and 5xx: the server could not serve the call now.
                return http.StatusCode is null
                    or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
                    || (int)http.StatusCode >= 500;
            }

            if (current is TimeoutException)
            {
                return true;
            }
        }

        return false;
    }
}
