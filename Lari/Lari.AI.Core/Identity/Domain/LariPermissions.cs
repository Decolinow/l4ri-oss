namespace Lari.AI.Core.Identity.Domain;

/// <summary>Ids of the platform permissions. A profile grants a user the permissions it lists.</summary>
public static class LariPermissions
{
    /// <summary>Run agents.</summary>
    public const string RunsExecute = "lari.runs.execute";
    /// <summary>Call tools from agents.</summary>
    public const string ToolsExecute = "lari.tools.execute";
    /// <summary>Approve privileged tool calls.</summary>
    public const string ToolsPrivileged = "lari.tools.privileged";
    /// <summary>Manage access profiles.</summary>
    public const string ProfilesManage = "lari.profiles.manage";
    /// <summary>Manage agents.</summary>
    public const string AgentsManage = "lari.agents.manage";
    /// <summary>Configure the system settings.</summary>
    public const string SystemConfigure = "lari.system.configure";
    /// <summary>Manage tenants.</summary>
    public const string TenantsManage = "lari.tenants.manage";

    /// <summary>
    /// List the runs of every user of the tenant (<c>GET /api/admin/runs</c>). Tenant-level, not host-level: it never crosses tenants.
    /// Granted to the tenant administrator and to the first administrator at registration; there is no backfill for an existing install.
    /// </summary>
    public const string RunsReadAll = "lari.runs.read_all";

    /// <summary>Read the install-wide part of the system status (host persistence, storage provider, telemetry hosts, build).</summary>
    public const string PlatformView = "lari.platform.view";

    /// <summary>Approve, reject, resume, cancel and subscribe to runs owned by someone else (REST and hub), and the approvals inboxes.</summary>
    public const string RunsManageAll = "lari.runs.manage_all";

    /// <summary>Repeat one of the caller's own runs from one of its steps.</summary>
    public const string RunsFork = "lari.runs.fork";

    /// <summary>See one's own work plans. Plans of other users need <see cref="RunsReadAll"/> too.</summary>
    public const string PlansRead = "lari.plans.read";

    /// <summary>Create, edit, pause and cancel work plans and mark their tasks done.</summary>
    public const string PlansManage = "lari.plans.manage";

    /// <summary>Approve or reject a work plan before it spends.</summary>
    public const string PlansApprove = "lari.plans.approve";

    /// <summary>Set the organization's work plan limits and approval mode.</summary>
    public const string PlansSettings = "lari.plans.settings";

    /// <summary>Read and delete another user's memories (<c>/api/lari/memories?userId=</c>).</summary>
    public const string MemoriesManageAll = "lari.memories.manage_all";

    /// <summary>List and delete the generated and uploaded media of another user (<c>/api/admin/media?userId=</c>). Every use is audited.</summary>
    public const string MediaManageAll = "lari.media.manage_all";

    /// <summary>
    /// Read the memory graph and the memory detail of another user (<c>/api/admin/memory/graph</c>), read-only: unlike
    /// <see cref="MemoriesManageAll"/> it cannot delete. Every view of another user's graph is written to the security audit.
    /// </summary>
    public const string MemoriesReadAll = "lari.memories.read_all";

    /// <summary>Use the built-in <c>write_file</c> and <c>replace_text</c> tools.</summary>
    public const string ToolsFilesWrite = "lari.tools.files.write";

    /// <summary>Use the built-in <c>delete_file</c> and <c>move</c> tools.</summary>
    public const string ToolsFilesManage = "lari.tools.files.manage";

    /// <summary>
    /// RAG collections and policies, memory policies and ranking, the graph explorer. It also allows downloading the source file
    /// of any document of the tenant when downloads are allowed and the document is not reference only.
    /// </summary>
    public const string KnowledgeManage = "lari.knowledge.manage";

    /// <summary>Managed API tools, MCP servers and their OAuth sign-in.</summary>
    public const string IntegrationsManage = "lari.integrations.manage";

    /// <summary>Read the security audit trail (<c>GET /api/admin/security-audit</c>).</summary>
    public const string AuditRead = "lari.audit.read";

    /// <summary>Budgets, price overrides, the pricing catalogue and overview, usage rollups, repricing and the Parquet export.</summary>
    public const string BillingManage = "lari.billing.manage";

    /// <summary>Read the usage analytics (<c>GET /api/admin/analytics/usage</c>).</summary>
    public const string UsageRead = "lari.usage.read";

    /// <summary>Create, list and delete the tenant's secrets.</summary>
    public const string SecretsManage = "lari.secrets.manage";

    /// <summary>Configure the channels of the tenant (<c>api/admin/channels/whatsapp</c>).</summary>
    public const string ChannelsManage = "lari.channels.manage";
    /// <summary>Use the WhatsApp simulator: fake phones, simulated messages and attack commands.</summary>
    public const string ChannelsSimulate = "lari.channels.simulate";

    /// <summary>Read the tenant part of the system status (<c>GET /api/admin/system/*</c>).</summary>
    public const string StatusView = "lari.status.view";

    /// <summary>
    /// Permissions that act across tenants (the tenant catalog and host pricing policies check
    /// them). They are never granted by registration defaults or by a caller that lacks them.
    /// </summary>
    public static IReadOnlyList<string> HostLevel { get; } = [TenantsManage, PlatformView];
}
