using System.Text.RegularExpressions;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>Why a layer failed, safe for a log: the category and the message, without long tokens and never with the checked text.</summary>
internal static partial class GuardrailFailureReason
{
    private const int MaxLength = 300;
    private const int Echo = 16;

    public static string Describe(Exception exception, string content)
    {
        var message = Token().Replace(exception.Message.ReplaceLineEndings(" "), "***");
        if (Repeats(exception.Message, content))
        {
            message = "(message withheld: it repeats the checked text)";
        }
        else if (message.Length > MaxLength)
        {
            message = message[..MaxLength];
        }

        return exception is LariException lari ? $"{lari.Category}: {message}" : message;
    }

    private static bool Repeats(string message, string content)
    {
        var size = Math.Min(Echo, content.Length);
        for (var start = 0; size >= 4 && start + size <= message.Length; start++)
        {
            if (content.Contains(message.Substring(start, size), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // Long runs with a digit: keys, tokens and ids.
    [GeneratedRegex(@"(?=[A-Za-z0-9_\-+/=]*\d)[A-Za-z0-9_\-+/=]{20,}")]
    private static partial Regex Token();
}
