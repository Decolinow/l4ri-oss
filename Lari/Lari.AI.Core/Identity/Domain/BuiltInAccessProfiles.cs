namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// The four profiles defined in code. They exist in every tenant without a seeding step, cannot be created, edited or deleted, and are
/// the only profiles whose names become role claims. The Administrator profile is computed: every tenant-level permission of
/// <see cref="LariPermissionCatalog"/>, so a release that adds a permission gives it to every tenant's administrators at once.
/// </summary>
public static class BuiltInAccessProfiles
{
    /// <summary>Id of the Administrator profile.</summary>
    public const string AdministratorId = "administrator";
    /// <summary>Id of the Developer profile.</summary>
    public const string DeveloperId = "developer";
    /// <summary>Id of the Operator profile.</summary>
    public const string OperatorId = "operator";
    /// <summary>Id of the Viewer profile.</summary>
    public const string ViewerId = "viewer";

    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    /// <summary>The Administrator profile: every tenant-level permission. It cannot be edited.</summary>
    public static AccessProfile Administrator { get; } = Create(
        AdministratorId,
        LariRoles.Administrator,
        "Every permission of the organization. Cannot be edited; clone it to make a custom profile.",
        LariPermissionCatalog.TenantLevelIds);

    /// <summary>The Developer profile: run agents and tools and write and manage files.</summary>
    public static AccessProfile Developer { get; } = Create(
        DeveloperId,
        LariRoles.Developer,
        "Chat with the agents and use the file tools that write and manage files.",
        [LariPermissions.RunsExecute, LariPermissions.ToolsExecute, LariPermissions.ToolsFilesWrite, LariPermissions.ToolsFilesManage]);

    /// <summary>
    /// The Operator profile: run agents and tools, approve privileged tool calls and manage files.
    /// </summary>
    public static AccessProfile Operator { get; } = Create(
        OperatorId,
        LariRoles.Operator,
        "Chat with the agents, approve privileged tool calls and delete or move files.",
        [LariPermissions.RunsExecute, LariPermissions.ToolsExecute, LariPermissions.ToolsPrivileged, LariPermissions.ToolsFilesManage]);

    /// <summary>The Viewer profile: run agents only.</summary>
    public static AccessProfile Viewer { get; } = Create(
        ViewerId,
        LariRoles.Viewer,
        "Chat with the agents.",
        [LariPermissions.RunsExecute]);

    /// <summary>The built-in profiles in display order.</summary>
    public static IReadOnlyList<AccessProfile> All { get; } = [Administrator, Developer, Operator, Viewer];

    /// <summary>The built-in profile with this id (case-insensitive), or null.</summary>
    public static AccessProfile? Find(string? id)
    {
        var key = AccessProfileRules.NormalizeId(id);
        return All.FirstOrDefault(profile => profile.Id == key);
    }

    /// <summary>Whether <paramref name="id"/> is the id of a built-in profile.</summary>
    public static bool IsBuiltInId(string? id) => Find(id) is not null;

    /// <summary>True when the name key is the key of a built-in name (the reserved names).</summary>
    public static bool IsReservedNameKey(string nameKey) => All.Any(profile => profile.NameKey == nameKey);

    private static AccessProfile Create(string id, string name, string description, IReadOnlyList<string> permissions)
        => new(
            id,
            TenantId: string.Empty,
            name,
            AccessProfileRules.NameKey(name),
            description,
            AccessProfileRules.NormalizePermissions(permissions),
            BuiltIn: true,
            Version: 0,
            Epoch,
            CreatedBy: null,
            Epoch,
            UpdatedBy: null);
}
