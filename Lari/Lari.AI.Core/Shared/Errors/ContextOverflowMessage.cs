namespace Lari.AI.Core.Shared.Errors;

/// <summary>
/// Recognizes, from the text or the error code of a provider failure, that a request was longer than the model's context
/// window. Providers that send a structured code or status should be classified by it first; this covers those that only
/// say so in words. A limit on tokens per unit of time, a spending quota and a limit on the output alone do not match,
/// because making the prompt shorter is not the answer to them.
/// </summary>
public static class ContextOverflowMessage
{
    // Checked first: these failures also talk about tokens and limits.
    private static readonly string[] RateOrQuotaMarkers =
    [
        "rate limit",
        "rate_limit",
        "ratelimit",
        "per minute",
        "per min",
        "per day",
        "throttl",
        "wait before trying again",
        "quota"
    ];

    private static readonly string[] OverflowMarkers =
    [
        // Error codes and types.
        "context_length_exceeded",
        "exceed_context_size_error",
        "model_context_window_exceeded",
        "request_too_large",

        "maximum context length",
        "maximum context limit",
        "max context size",
        "exceeded max context length",
        "context length exceeded",
        "exceed context limit",
        "exceeds the context length",
        "longer than the context length",
        "longer than the model's context length",
        "greater than the context length",
        "exceeds the context window",
        "exceed the context window",
        "exceeded the context window",
        "exceeds the model's context window",
        "context window exceeded",
        "available context size",
        "context size has been exceeded",
        "context length of only",
        "when context overflows",
        "when context the overflows",
        "prompt is too long",
        "prompt too long",
        "input is too long for requested model",
        "input context is too long",
        "input tokens exceeded",
        "too many input tokens",
        "too many total text bytes",
        "tokens in the prompt exceeds",
        "tokens in request more than max tokens",
        "input token limit exceeded",
        "exceeds the input token limit",
        "reduce the length of the messages",
        "reduce the length of the input prompt"
    ];

    /// <summary>Whether <paramref name="message"/> reports a request longer than the model's context window.</summary>
    /// <param name="message">The error message or error code; <see langword="null"/> and empty never match.</param>
    public static bool Matches(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        // Some services write the apostrophe of "model's" as U+2019.
        var text = message.Replace('’', '\'');
        if (ContainsAny(text, RateOrQuotaMarkers))
        {
            return false;
        }

        return ContainsAny(text, OverflowMarkers)
            // "The input token count (N) exceeds the maximum number of tokens allowed", "... but model only supports up to M".
            || (Contains(text, "input token count") && (Contains(text, "exceed") || Contains(text, "only supports up to")));
    }

    private static bool ContainsAny(string text, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (Contains(text, marker))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Contains(string text, string marker) => text.Contains(marker, StringComparison.OrdinalIgnoreCase);
}
