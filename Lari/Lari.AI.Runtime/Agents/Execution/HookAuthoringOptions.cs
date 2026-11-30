using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Agents.Execution;

/// <summary>
/// Who may author and run command hooks (<c>BashCommand</c> and <c>Script</c>). Command hooks run operator-owned shell
/// text with the host process's rights and the host allowlist is global, so a tenant must be named explicitly in
/// <c>Runtime:Hooks:CommandHookTenants</c>. The default is empty: no tenant may author or run a command hook.
/// </summary>
public sealed class HookAuthoringOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Runtime:Hooks";

    /// <summary>Options that allow no tenant to author command hooks.</summary>
    public static HookAuthoringOptions Empty { get; } = new();

    private readonly HashSet<string> _commandHookTenants;

    /// <summary>Creates the options for the named tenants; blank entries are ignored.</summary>
    public HookAuthoringOptions(IEnumerable<string>? commandHookTenants = null)
    {
        _commandHookTenants = new HashSet<string>(
            (commandHookTenants ?? []).Where(tenant => !string.IsNullOrWhiteSpace(tenant)).Select(tenant => tenant.Trim()),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The tenants that may author command hooks.</summary>
    public IReadOnlyCollection<string> CommandHookTenants => _commandHookTenants;

    /// <summary>Whether the tenant may author and run command hooks (ignoring case).</summary>
    public bool AllowsCommandHooks(string? tenantId)
        => !string.IsNullOrWhiteSpace(tenantId) && _commandHookTenants.Contains(tenantId.Trim());

    /// <summary>Reads <c>Runtime:Hooks:CommandHookTenants</c>; no tenant when it is missing or empty.</summary>
    public static HookAuthoringOptions FromConfiguration(IConfiguration? configuration)
    {
        var tenants = configuration?.GetSection(SectionName).GetSection("CommandHookTenants").Get<string[]>();
        return tenants is { Length: > 0 } ? new HookAuthoringOptions(tenants) : Empty;
    }
}
