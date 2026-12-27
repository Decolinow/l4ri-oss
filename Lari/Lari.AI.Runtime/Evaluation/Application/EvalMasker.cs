using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>Hides personal data and secrets in text taken from real conversations before it is stored as a case or exported in a report.</summary>
public static partial class EvalMasker
{
    /// <summary>Replaces e-mail addresses, phone numbers, personal and company documents, card numbers and long bearer tokens with a label.</summary>
    public static string Mask(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var masked = Secret().Replace(text, "[secret]");
        masked = Email().Replace(masked, "[email]");
        masked = Cnpj().Replace(masked, "[document]");
        masked = Cpf().Replace(masked, "[document]");
        masked = Card().Replace(masked, "[card]");
        masked = Phone().Replace(masked, "[phone]");
        return Cpf11().Replace(masked, "[document]");
    }

    [GeneratedRegex(@"(?i)\b(?:bearer|token|api[_-]?key)\s*[:=]?\s*[A-Za-z0-9._\-]{20,}")]
    private static partial Regex Secret();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"\b\d{2}\.\d{3}\.\d{3}/\d{4}-\d{2}\b|\b\d{14}\b")]
    private static partial Regex Cnpj();

    [GeneratedRegex(@"\b\d{3}\.\d{3}\.\d{3}-\d{2}\b")]
    private static partial Regex Cpf();

    [GeneratedRegex(@"\b(?:\d{4}[ \-]){3}\d{4}\b")]
    private static partial Regex Card();

    [GeneratedRegex(@"(?<![\w\[])(?:\+\d{1,3}[ \-]?)?(?:\(\d{2}\)|\d{2})[ \-]?9?\d{4}[ \-]?\d{4}(?![\w\]])")]
    private static partial Regex Phone();

    [GeneratedRegex(@"\b\d{11}\b")]
    private static partial Regex Cpf11();
}
