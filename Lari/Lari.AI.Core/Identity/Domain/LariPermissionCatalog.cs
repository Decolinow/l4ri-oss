namespace Lari.AI.Core.Identity.Domain;

/// <summary>An area of the permission catalogue (a group of related permissions the console renders as one section).</summary>
public sealed record PermissionArea(string Id, string Label, int Order);

/// <summary>
/// One permission of the platform catalogue: id, area, label and description a person can read, whether it is host-level
/// (granted to people through the membership, never put in an access profile) and whether it is a governance permission: one that is
/// administrator-equivalent or reaches the data of other users (everything except plain use of the agents and tools and the status
/// view), so it may be part of a profile but is never handed out by a registration default.
/// </summary>
public sealed record PermissionDefinition(
    string Id,
    string AreaId,
    string Label,
    string Description,
    bool HostLevel = false,
    bool Governance = false);

/// <summary>
/// The platform permissions the host knows, grouped by area, with a label and a description. Every <see cref="LariPermissions"/>
/// constant has exactly one entry (an architecture test enforces both directions). Tool-defined permissions (for example
/// <c>mail.send</c>) are not listed here: the catalogue service adds them from the tool registry.
/// </summary>
public static class LariPermissionCatalog
{
    /// <summary>Area of the permissions about running agents.</summary>
    public const string RunsArea = "runs";
    /// <summary>Area of the permissions about running tools.</summary>
    public const string ToolsArea = "tools";
    /// <summary>Area of the permissions about managing agents.</summary>
    public const string AgentsArea = "agents";
    /// <summary>Area of the governance permissions.</summary>
    public const string GovernanceArea = "governance";
    /// <summary>Area of the platform permissions.</summary>
    public const string PlatformArea = "platform";
    /// <summary>Area of the host-level permissions.</summary>
    public const string HostArea = "host";

    /// <summary>The areas, in display order.</summary>
    public static IReadOnlyList<PermissionArea> Areas { get; } =
    [
        new(RunsArea, "Runs and chat", 10),
        new(ToolsArea, "Tools", 20),
        new(AgentsArea, "Agents and knowledge", 30),
        new(GovernanceArea, "Governance", 40),
        new(PlatformArea, "Platform", 50),
        new(HostArea, "Host (never in a profile)", 90)
    ];

    /// <summary>Every platform permission, tenant-level and host-level.</summary>
    public static IReadOnlyList<PermissionDefinition> Platform { get; } =
    [
        new(LariPermissions.RunsExecute, RunsArea, "Run agents", "Start runs and see the agents the profile may use."),
        new(LariPermissions.RunsReadAll, RunsArea, "Read every user's runs", "List the runs of every user of the tenant (run history).", Governance: true),
        new(LariPermissions.RunsManageAll, RunsArea, "Act on other users' runs", "Approve, reject, resume, cancel and follow runs that belong to someone else, and use the approvals inboxes.", Governance: true),
        new(LariPermissions.MemoriesManageAll, RunsArea, "Manage other users' memories", "Read and delete the memories of another user.", Governance: true),
        new(LariPermissions.MemoriesReadAll, RunsArea, "Read other users' memory graph", "Read the memory graph and the memories of another user, without the power to delete them. Every view is audited.", Governance: true),
        new(LariPermissions.ToolsExecute, ToolsArea, "Use tools", "Run the tools that list this permission (all built-in tools do)."),
        new(LariPermissions.ToolsPrivileged, ToolsArea, "Approve privileged tools", "Approve a call to a privileged tool, and run the tools that list this permission.", Governance: true),
        new(LariPermissions.ToolsFilesWrite, ToolsArea, "Write and edit files", "Use the write_file and replace_text tools.", Governance: true),
        new(LariPermissions.ToolsFilesManage, ToolsArea, "Delete and move files", "Use the delete_file and move tools.", Governance: true),
        new(LariPermissions.AgentsManage, AgentsArea, "Manage agents", "Agents and their overrides, the tool list, agent providers, hook commands, prompts, skills and placeholders.", Governance: true),
        new(LariPermissions.KnowledgeManage, AgentsArea, "Manage knowledge", "RAG collections and policies, memory policies and ranking, and the graph explorer.", Governance: true),
        new(LariPermissions.IntegrationsManage, AgentsArea, "Manage integrations", "Managed API tools, MCP servers and the OAuth sign-in of MCP servers.", Governance: true),
        new(LariPermissions.ProfilesManage, GovernanceArea, "Manage users and access profiles", "Users, new accounts, access profiles and the registration defaults.", Governance: true),
        new(LariPermissions.AuditRead, GovernanceArea, "Read the security audit trail", "Read the security audit entries of the tenant.", Governance: true),
        new(LariPermissions.BillingManage, GovernanceArea, "Manage budgets and pricing", "Budgets, price overrides, the pricing catalogue and overview, usage rollups, repricing and the Parquet export.", Governance: true),
        new(LariPermissions.UsageRead, GovernanceArea, "Read usage analytics", "Read the usage analytics of the tenant.", Governance: true),
        new(LariPermissions.SystemConfigure, PlatformArea, "Configure the system", "Settings, context and presentation settings, modules and their parameters, and storage preferences.", Governance: true),
        new(LariPermissions.SecretsManage, PlatformArea, "Manage secrets", "Create, list and delete the secrets of the tenant.", Governance: true),
        new(LariPermissions.StatusView, PlatformArea, "View system status", "Read the system status of the tenant."),
        new(LariPermissions.TenantsManage, HostArea, "Manage tenants", "The tenant catalogue, host pricing and the access of people to other tenants.", HostLevel: true),
        new(LariPermissions.PlatformView, HostArea, "View platform health", "The install-wide part of the system status.", HostLevel: true)
    ];

    /// <summary>The platform permissions that can be put in a profile (everything but the host-level ones), in catalogue order.</summary>
    public static IReadOnlyList<PermissionDefinition> TenantLevel { get; } =
        Platform.Where(permission => !permission.HostLevel).ToArray();

    /// <summary>The ids of <see cref="TenantLevel"/>; this is the permission set of the built-in Administrator profile.</summary>
    public static IReadOnlyList<string> TenantLevelIds { get; } =
        TenantLevel.Select(permission => permission.Id).ToArray();

    /// <summary>True when <paramref name="permission"/> is an id of the platform catalogue (tenant-level or host-level).</summary>
    public static bool IsPlatform(string? permission)
        => !string.IsNullOrWhiteSpace(permission)
            && Platform.Any(entry => string.Equals(entry.Id, permission.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when <paramref name="permission"/> is a platform permission flagged <see cref="PermissionDefinition.Governance"/>. Such a
    /// permission may be part of a profile but never of a profile that is a registration default.
    /// </summary>
    public static bool IsGovernance(string? permission)
        => !string.IsNullOrWhiteSpace(permission)
            && Platform.Any(entry => entry.Governance && string.Equals(entry.Id, permission.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>True when <paramref name="permission"/> is host-level (<see cref="LariPermissions.HostLevel"/>).</summary>
    public static bool IsHostLevel(string? permission)
        => !string.IsNullOrWhiteSpace(permission)
            && LariPermissions.HostLevel.Contains(permission.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True for a permission the platform defines (<c>lari.*</c>) whether or not it is in the catalogue; used by the grant rule,
    /// which lets an Administrator hand out only tool-defined permissions beyond what it holds.
    /// </summary>
    public static bool IsPlatformNamespace(string? permission)
        => !string.IsNullOrWhiteSpace(permission)
            && permission.Trim().StartsWith("lari.", StringComparison.OrdinalIgnoreCase);
}
