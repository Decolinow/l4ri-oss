using System.Text.RegularExpressions;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Secrets.Domain;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// The built-in write guard: refuses a memory that holds an API key or token of a known shape, a bearer token, the header of a
/// private key or a payment card number (digits that pass the Luhn check). A secret stored as a memory would travel to the
/// embedding provider, the audit excerpt and every later prompt.
/// </summary>
public sealed partial class SecretPatternMemoryWriteGuard : IMemoryWriteGuard
{
    /// <inheritdoc />
    public string? FindViolation(string tenantId, string userId, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (PlaintextSecretDetector.Detect(text) is { } kind)
        {
            return $"The memory looks like it contains a secret ({kind}); secrets are not stored as memories.";
        }

        if (BearerToken().IsMatch(text))
        {
            return "The memory looks like it contains a bearer token; secrets are not stored as memories.";
        }

        if (PrivateKeyHeader().IsMatch(text))
        {
            return "The memory looks like it contains a private key; secrets are not stored as memories.";
        }

        foreach (Match candidate in CardCandidate().Matches(text))
        {
            if (PassesLuhn(candidate.Value))
            {
                return "The memory looks like it contains a payment card number; it is not stored as a memory.";
            }
        }

        return null;
    }

    private static bool PassesLuhn(string candidate)
    {
        var digits = candidate.Where(char.IsDigit).Select(c => c - '0').ToArray();
        if (digits.Length is < 13 or > 19 || digits.Distinct().Count() == 1)
        {
            return false;
        }

        var sum = 0;
        var alternate = false;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index];
            if (alternate)
            {
                digit *= 2;
                if (digit > 9)
                {
                    digit -= 9;
                }
            }

            sum += digit;
            alternate = !alternate;
        }

        return sum % 10 == 0;
    }

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/]{20,}=*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyHeader();

    [GeneratedRegex(@"(?<!\d)(?:\d[ -]?){12,18}\d(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex CardCandidate();
}
