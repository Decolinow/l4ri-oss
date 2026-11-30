using System.Text.RegularExpressions;
using Lari.AI.Core.Integrations.Domain;

namespace Lari.AI.Runtime.Integrations.ManagedApi;

/// <summary>
/// Masks the sensitive header values of API tools before they are shown, and keeps the stored value when an edit returns a mask.
/// </summary>
public static partial class ApiToolHeaderMasking
{
    private const int VisibleSuffixLength = 4;

    // A header whose name ends in one of these words carries a credential: Authorization, X-Api-Key, X-Auth-Token,
    // Client-Secret, Cookie... Idempotency-Key and similar are identifiers, not credentials.
    [GeneratedRegex("^(?:.*[-_])?(?:authorization|api-?key|key|token|secret|password|passwd|bearer|cookie|credentials?)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveHeaderNamePattern();

    [GeneratedRegex(@"^\$\{\{\s*secret:[A-Za-z0-9_.-]+\s*\}\}$", RegexOptions.CultureInvariant)]
    private static partial Regex SecretReferencePattern();

    private static readonly HashSet<string> NotCredentials = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idempotency-Key", "X-Idempotency-Key", "Cache-Key", "X-Request-Key", "Sort-Key", "X-Correlation-Key"
    };

    /// <summary>Whether the header name is one that carries a credential.</summary>
    public static bool IsSensitiveHeaderName(string? name)
        => !string.IsNullOrWhiteSpace(name)
            && !NotCredentials.Contains(name.Trim())
            && SensitiveHeaderNamePattern().IsMatch(name.Trim());

    /// <summary>True for a value that is only a reference to a tenant secret (<c>${{secret:key}}</c>): it is not a credential.</summary>
    public static bool IsSecretReference(string? value)
        => !string.IsNullOrWhiteSpace(value) && SecretReferencePattern().IsMatch(value.Trim());

    /// <summary>
    /// True for a header that stores a credential as its value: a credential-like name whose value is neither a secret
    /// reference nor a template with placeholders.
    /// </summary>
    public static bool IsRawCredentialHeader(string? name, string? value)
        => IsSensitiveHeaderName(name)
            && !string.IsNullOrWhiteSpace(value)
            && !value.Contains("{{", StringComparison.Ordinal);

    /// <summary>Returns the mask of a value.</summary>
    public static string MaskValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return value.Length <= VisibleSuffixLength
            ? new string('*', Math.Max(value.Length, 1))
            : new string('*', value.Length - VisibleSuffixLength)
                + value[^VisibleSuffixLength..];
    }

    /// <summary>Returns the mask of a value; same as <see cref="MaskValue"/>.</summary>
    public static string Mask(string value) => MaskValue(value);

    /// <summary>Returns the tool with the values of its sensitive headers masked.</summary>
    public static ApiToolRecord MaskHeaders(ApiToolRecord tool)
        => tool with
        {
            Headers = tool.Headers.ToDictionary(
                header => header.Key,
                header => IsSensitiveHeaderName(header.Key) && !IsSecretReference(header.Value)
                    ? MaskValue(header.Value)
                    : header.Value)
        };

    [GeneratedRegex(@"^\*+[^*]{0,4}$", RegexOptions.CultureInvariant)]
    private static partial Regex MaskShapePattern();

    /// <summary>True for text shaped like <see cref="MaskValue"/> output: stars, then at most four visible characters.</summary>
    public static bool LooksMasked(string? value)
        => !string.IsNullOrEmpty(value) && MaskShapePattern().IsMatch(value);

    /// <summary>
    /// Takes the incoming headers, keeping the stored value of every header whose incoming value is still a mask.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReconcileMaskedHeaders(
        IReadOnlyDictionary<string, string> incoming,
        IReadOnlyDictionary<string, string> existing)
        => incoming
            // A masked value whose header no longer exists (its credential was moved to a secret) is not a value to store.
            .Where(header => !(IsSensitiveHeaderName(header.Key)
                && LooksMasked(header.Value)
                && !existing.ContainsKey(header.Key)))
            .ToDictionary(
            header => header.Key,
            header => existing.TryGetValue(header.Key, out var existingValue)
                && header.Value == MaskValue(existingValue)
                    ? existingValue
                    : header.Value);
}
