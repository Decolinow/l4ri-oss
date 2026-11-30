using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Default <see cref="IContextLengthExceededDetector"/>: matches common
/// substrings providers use for "the prompt exceeds the model's context
/// window" errors. A safety net for providers without a dedicated
/// <see cref="IContextLengthExceededDetector"/> registered from their own
/// <c>Lari.AI.Providers.*</c> package (which can inspect the actual status
/// code and error-body shape).
/// </summary>
public sealed class HeuristicContextLengthExceededDetector : IContextLengthExceededDetector
{
    private static readonly string[] Markers =
    [
        "context length",
        "context_length",
        "maximum context",
        "context window",
        "too many tokens",
        "token limit",
        "reduce the length of the messages"
    ];

    /// <inheritdoc />
    public bool IsContextLengthExceeded(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var message = current.Message;
            if (string.IsNullOrEmpty(message))
            {
                continue;
            }

            foreach (var marker in Markers)
            {
                if (message.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
