using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Agents.Execution;

/// <summary>
/// Who may author and run command hooks (<c>BashCommand</c> and <c>Script</c>), and the limits of the process a command hook runs in.
/// A command is operator-owned shell text and the host allowlist is global, so a tenant must be named explicitly in
/// <c>Runtime:Hooks:CommandHookTenants</c>. The default is empty: no tenant may author or run a command hook.
/// A command runs in a restricted process: a minimal environment (the <c>LARI_HOOK_*</c> variables and a minimal <c>PATH</c>, plus
/// <c>SystemRoot</c> on Windows), a fresh empty working folder under <see cref="ScratchRoot"/>, a closed standard input, a cap on its
/// output and the command time limit.
/// </summary>
public sealed class HookAuthoringOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Runtime:Hooks";

    /// <summary>The default for <see cref="MaxConcurrentCommandsPerTenant"/>.</summary>
    public const int DefaultMaxConcurrentCommandsPerTenant = 2;

    /// <summary>The default for <see cref="MaxCommandOutputBytes"/>.</summary>
    public const long DefaultMaxCommandOutputBytes = 16L * 1024 * 1024;

    /// <summary>Options that allow no tenant to author command hooks.</summary>
    public static HookAuthoringOptions Empty { get; } = new();

    private readonly HashSet<string> _commandHookTenants;
    private readonly HashSet<string> _inheritedEnvironmentTenants;
    private readonly int _maxConcurrentCommandsPerTenant = DefaultMaxConcurrentCommandsPerTenant;
    private readonly long _maxCommandOutputBytes = DefaultMaxCommandOutputBytes;
    private readonly string? _scratchRoot;

    /// <summary>
    /// Creates the options for the named tenants; blank entries are ignored. <paramref name="inheritedEnvironmentTenants"/> names the
    /// tenants whose commands keep the host's inherited environment (see <see cref="InheritsHostEnvironment"/>).
    /// </summary>
    public HookAuthoringOptions(IEnumerable<string>? commandHookTenants = null, IEnumerable<string>? inheritedEnvironmentTenants = null)
    {
        _commandHookTenants = ToSet(commandHookTenants);
        _inheritedEnvironmentTenants = ToSet(inheritedEnvironmentTenants);
    }

    /// <summary>The tenants that may author command hooks.</summary>
    public IReadOnlyCollection<string> CommandHookTenants => _commandHookTenants;

    /// <summary>
    /// The tenants whose commands still start with the environment that the executor passed before commands were restricted (the host's
    /// <c>PATH</c>, <c>HOME</c>, <c>LANG</c> and <c>TZ</c>; on Windows <c>PATH</c>, <c>SystemRoot</c>, <c>ComSpec</c>, <c>PATHEXT</c>,
    /// <c>TEMP</c> and <c>TMP</c>). Empty by default: no tenant. It is read from <c>Runtime:Hooks:InheritHostEnvironmentTenants</c> and
    /// nowhere else, so neither an agent nor a request can widen it. The host's other variables (keys, connection strings) are never passed.
    /// </summary>
    public IReadOnlyCollection<string> InheritHostEnvironmentTenants => _inheritedEnvironmentTenants;

    /// <summary>
    /// The folder under which each command gets a fresh empty working folder, deleted when the command ends. <c>null</c> (the default) is
    /// <c>lari-hooks</c> under the system temp folder.
    /// </summary>
    public string? ScratchRoot
    {
        get => _scratchRoot;
        init => _scratchRoot = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>
    /// The most commands one tenant may run at the same time on this executor, so a tenant cannot take every one of the host's slots.
    /// Defaults to 2. The host keeps its own cap of 4 for all tenants together. Must be at least 1.
    /// </summary>
    public int MaxConcurrentCommandsPerTenant
    {
        get => _maxConcurrentCommandsPerTenant;
        init => _maxConcurrentCommandsPerTenant = value >= 1
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxConcurrentCommandsPerTenant must be at least 1.");
    }

    /// <summary>
    /// The most bytes a command may write to its standard output and error together; past it the command is killed and the hook fails.
    /// Defaults to 16 MiB. Must be at least 1.
    /// </summary>
    public long MaxCommandOutputBytes
    {
        get => _maxCommandOutputBytes;
        init => _maxCommandOutputBytes = value >= 1
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxCommandOutputBytes must be at least 1.");
    }

    /// <summary>Whether the tenant may author and run command hooks (ignoring case).</summary>
    public bool AllowsCommandHooks(string? tenantId)
        => !string.IsNullOrWhiteSpace(tenantId) && _commandHookTenants.Contains(tenantId.Trim());

    /// <summary>Whether the tenant's commands keep the inherited environment (ignoring case); false unless the operator listed the tenant.</summary>
    public bool InheritsHostEnvironment(string? tenantId)
        => !string.IsNullOrWhiteSpace(tenantId) && _inheritedEnvironmentTenants.Contains(tenantId.Trim());

    /// <summary>
    /// Reads <c>Runtime:Hooks</c>: <c>CommandHookTenants</c>, <c>InheritHostEnvironmentTenants</c>, <c>ScratchRoot</c>,
    /// <c>MaxConcurrentCommandsPerTenant</c> and <c>MaxCommandOutputBytes</c>. No tenant may run a command when the list is missing or empty.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A limit is below 1.</exception>
    public static HookAuthoringOptions FromConfiguration(IConfiguration? configuration)
    {
        var section = configuration?.GetSection(SectionName);
        if (section is null)
        {
            return Empty;
        }

        return new HookAuthoringOptions(
            section.GetSection("CommandHookTenants").Get<string[]>(),
            section.GetSection("InheritHostEnvironmentTenants").Get<string[]>())
        {
            ScratchRoot = section["ScratchRoot"],
            MaxConcurrentCommandsPerTenant = section.GetValue("MaxConcurrentCommandsPerTenant", DefaultMaxConcurrentCommandsPerTenant),
            MaxCommandOutputBytes = section.GetValue("MaxCommandOutputBytes", DefaultMaxCommandOutputBytes),
        };
    }

    private static HashSet<string> ToSet(IEnumerable<string>? values)
        => new(
            (values ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()),
            StringComparer.OrdinalIgnoreCase);
}
