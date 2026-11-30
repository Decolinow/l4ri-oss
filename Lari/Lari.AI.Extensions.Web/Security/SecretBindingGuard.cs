using Lari.AI.Core.Identity.Domain;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Integrations.Mcp;
using System.Security.Claims;
using System.Text.RegularExpressions;

namespace Lari.AI.Api.Security;

/// <summary>
/// Keeps a delegated integration or system administrator from reading a tenant secret through a connection they control. Managing
/// integrations (<c>lari.integrations.manage</c>) or the system (<c>lari.system.configure</c>) does not by itself let the holder
/// read a secret, but pointing an integration that carries a secret at an endpoint they choose, or binding an existing secret to one,
/// does: the secret is sent to that endpoint when the integration is called. So the caller must also hold <c>lari.secrets.manage</c>
/// when they (1) bind an existing secret to an API tool or MCP server (authentication from a secret, a secret environment variable,
/// the OAuth client secret), (2) change where an integration that carries a secret connects, (3) test or discover with such an
/// integration, or (4) change the endpoint or base URL of a provider module that has credentials. Integration work that involves no
/// secret stays possible with the integration permission alone, and clearing a binding needs nothing extra.
/// </summary>
internal static partial class SecretBindingGuard
{
    [GeneratedRegex("(?:endpoint|base_?url|url|uri|host)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex EndpointNamePattern();

    /// <summary>True when the caller holds <c>lari.secrets.manage</c>.</summary>
    public static bool MaySeeSecrets(ClaimsPrincipal user) => LariAuthorization.Has(user, LariPermissions.SecretsManage);

    public static bool Binds(ApiToolAuthentication? authentication)
        => authentication is { Type: not ApiToolAuthenticationType.None } && !string.IsNullOrWhiteSpace(authentication.SecretKey);

    /// <summary>Creating or updating an API tool: true when the saved tool would carry a secret that is new or whose endpoint changes.</summary>
    public static bool RequiresSecretsPermission(SaveApiToolCommand command, ApiToolRecord? existing)
    {
        var effective = command.Authentication is null ? existing?.Authentication : command.Authentication;
        if (!Binds(effective))
        {
            return false;
        }

        return existing is null
            || !SameAuthentication(effective, existing.Authentication)
            || !string.Equals(Trimmed(command.EndpointTemplate), Trimmed(existing.EndpointTemplate), StringComparison.Ordinal);
    }

    /// <summary>Creating or updating an MCP server: true when the saved server would carry a secret that is new or whose target changes.</summary>
    public static bool RequiresSecretsPermission(SaveMcpServerCommand command, McpServerRecord? existing)
    {
        // The same "omitted keeps the stored one" rules as the management service.
        var authentication = command.OAuth is not null
            ? null
            : command.Authentication is null ? existing?.Authentication : command.Authentication;
        var oauthKey = command.OAuth is not null
            ? command.OAuth.ClientSecretKey
            : command.Authentication is not null ? null : existing?.OAuth?.ClientSecretKey;
        IReadOnlyDictionary<string, string> secretEnvironment = command.SecretEnvironmentVariables
            ?? existing?.SecretEnvironmentVariables
            ?? new Dictionary<string, string>();
        if (!Binds(authentication) && string.IsNullOrWhiteSpace(oauthKey) && secretEnvironment.Count == 0)
        {
            return false;
        }

        if (existing is null)
        {
            return true;
        }

        if (!SameAuthentication(authentication, existing.Authentication)
            || !string.Equals(Trimmed(oauthKey), Trimmed(existing.OAuth?.ClientSecretKey), StringComparison.Ordinal)
            || !SameMap(secretEnvironment, existing.SecretEnvironmentVariables))
        {
            return true;
        }

        // The binding is unchanged; changing where the server connects or what it runs sends the secret somewhere else.
        var transport = string.IsNullOrWhiteSpace(command.Transport) ? McpTransports.Stdio : command.Transport.Trim().ToLowerInvariant();
        return !string.Equals(transport, existing.Transport, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Trimmed(command.Url), Trimmed(existing.Url), StringComparison.Ordinal)
            || !string.Equals(Trimmed(command.Command), Trimmed(existing.Command), StringComparison.Ordinal)
            || !string.Equals(Trimmed(command.Arguments), Trimmed(existing.Arguments), StringComparison.Ordinal)
            || !string.Equals(Trimmed(command.WorkingDirectory), Trimmed(existing.WorkingDirectory), StringComparison.Ordinal)
            || EnvironmentChanged(command, existing);
    }

    /// <summary>Testing an API tool sends its credential to its endpoint.</summary>
    public static bool Carries(ApiToolRecord tool) => Binds(tool.Authentication);

    /// <summary>Discovering the tools of an MCP server connects with its credential (or starts its command with its secret environment).</summary>
    public static bool Carries(McpServerRecord server)
        => Binds(server.Authentication)
            || !string.IsNullOrWhiteSpace(server.OAuth?.ClientSecretKey)
            || server.SecretEnvironmentVariables.Count > 0;

    /// <summary>
    /// A parameter that says where a provider module connects: declared as a URL, or named like an endpoint, base URL or host. Together with
    /// <see cref="HasCredentials"/> it decides whether changing it needs <c>lari.secrets.manage</c>.
    /// </summary>
    public static bool IsEndpointParameter(ModuleParameterDefinition parameter)
        => ModuleParameterTypes.Resolve(parameter) == ModuleParameterType.Url || EndpointNamePattern().IsMatch(parameter.Name);

    /// <summary>True when the module declares a secret parameter (an API key, a token): it carries credentials.</summary>
    public static bool HasCredentials(ModuleDescriptor module) => module.Parameters.Any(parameter => parameter.IsSecret);

    private static bool EnvironmentChanged(SaveMcpServerCommand command, McpServerRecord existing)
    {
        if (command.EnvironmentVariables is null)
        {
            return false;
        }

        // The admin screens echo masked values; a value that still equals its own mask is untouched.
        var reconciled = McpEnvironmentVariableMasking.ReconcileMasked(
            command.EnvironmentVariables.Where(variable => !string.IsNullOrWhiteSpace(variable.Key))
                .ToDictionary(variable => variable.Key.Trim(), variable => variable.Value, StringComparer.Ordinal),
            existing.EnvironmentVariables);
        return !SameMap(reconciled, existing.EnvironmentVariables);
    }

    private static bool SameAuthentication(ApiToolAuthentication? left, ApiToolAuthentication? right)
    {
        var leftBound = Binds(left);
        if (leftBound != Binds(right))
        {
            return false;
        }

        return !leftBound
            || (left!.Type == right!.Type
                && string.Equals(Trimmed(left.SecretKey), Trimmed(right.SecretKey), StringComparison.Ordinal)
                && string.Equals(Trimmed(left.HeaderName), Trimmed(right.HeaderName), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Trimmed(left.Username), Trimmed(right.Username), StringComparison.Ordinal));
    }

    private static bool SameMap(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right)
        => left.Count == right.Count
            && left.All(pair => right.TryGetValue(pair.Key, out var value) && string.Equals(pair.Value, value, StringComparison.Ordinal));

    private static string Trimmed(string? value) => value?.Trim() ?? string.Empty;
}
