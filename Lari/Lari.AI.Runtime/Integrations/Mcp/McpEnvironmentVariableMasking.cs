using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Runtime.Integrations.ManagedApi;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// Masks <see cref="McpServerRecord.EnvironmentVariables"/> values before
/// they are returned from an admin endpoint — the same rationale as
/// <see cref="ApiToolHeaderMasking"/> for <see cref="ApiToolRecord.Headers"/>,
/// applied to the MCP server's process environment instead of HTTP headers.
/// </summary>
public static partial class McpEnvironmentVariableMasking
{
    [System.Text.RegularExpressions.GeneratedRegex(
        "^(?:.*_)?(?:API_?KEY|KEY|TOKEN|SECRET|PASSWORD|PASSWD|PASSPHRASE|CREDENTIALS?|AUTHORIZATION)$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex CredentialNamePattern();

    /// <summary>True for an environment variable whose name says it holds a credential (<c>GITHUB_TOKEN</c>, <c>DB_PASSWORD</c>).</summary>
    public static bool IsCredentialName(string? name)
        => !string.IsNullOrWhiteSpace(name) && CredentialNamePattern().IsMatch(name.Trim());

    /// <summary>
    /// Returns the server with the values of its environment variables masked, so they can be shown without leaking secrets.
    /// </summary>
    public static McpServerRecord Mask(McpServerRecord server)
        => server with
        {
            EnvironmentVariables = server.EnvironmentVariables.ToDictionary(
                variable => variable.Key,
                variable => ApiToolHeaderMasking.Mask(variable.Value))
        };

    /// <summary>
    /// Takes the incoming variables, keeping the stored value of every variable whose incoming value is still a mask.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReconcileMasked(
        IReadOnlyDictionary<string, string> incoming,
        IReadOnlyDictionary<string, string> existing)
        => incoming
            // A masked value whose variable no longer exists as a plain value (moved to a secret) is not a value to store.
            .Where(variable => !(ApiToolHeaderMasking.LooksMasked(variable.Value)
                && !existing.ContainsKey(variable.Key)))
            .ToDictionary(
            variable => variable.Key,
            variable => existing.TryGetValue(variable.Key, out var existingValue)
                && variable.Value == ApiToolHeaderMasking.Mask(existingValue)
                    ? existingValue
                    : variable.Value);
}
