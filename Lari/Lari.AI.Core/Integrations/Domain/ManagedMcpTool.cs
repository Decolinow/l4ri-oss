using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Integrations.Domain;

/// <summary>
/// One tool of a managed MCP server, with the access rules an administrator set on it.
/// </summary>
/// <param name="SourceName">Name of the tool at the MCP server.</param>
/// <param name="ExposedName">Name of the tool as the model sees it.</param>
/// <param name="Description">What the tool does, shown to the model.</param>
/// <param name="InputSchema">JSON schema of the tool's arguments.</param>
/// <param name="Parameters">The parameters derived from the schema.</param>
/// <param name="IsEnabled">Whether agents can call the tool.</param>
/// <param name="Risk">Risk class of the tool.</param>
/// <param name="RequiresApproval">Whether a call needs an approval.</param>
/// <param name="RequiredRoles">Roles of which the caller needs at least one; empty for none.</param>
/// <param name="RequiredPermissions">Permissions the caller needs. An empty list reads as <c>lari.tools.execute</c> unless <c>NoPermissionRequired</c> is set.</param>
public sealed record ManagedMcpTool(
    string SourceName,
    string ExposedName,
    string Description,
    string InputSchema,
    IReadOnlyList<ToolParameterDescriptor> Parameters,
    bool IsEnabled,
    ToolRisk Risk,
    bool RequiresApproval,
    IReadOnlyList<string> RequiredRoles,
    IReadOnlyList<string> RequiredPermissions)
{
    private readonly IReadOnlyList<string> _requiredPermissions = RequiredPermissions;

    /// <summary>Permissions the caller needs. An empty list reads as <c>lari.tools.execute</c> unless <see cref="NoPermissionRequired"/> is set, so a tool saved without a choice, or before this default existed, is not open to every caller.</summary>
    public IReadOnlyList<string> RequiredPermissions
    {
        get => _requiredPermissions is { Count: > 0 } || NoPermissionRequired
            ? _requiredPermissions ?? []
            : ToolPermissionDefaults.ManagedTool;
        init => _requiredPermissions = value;
    }

    /// <summary>True when an administrator saved an explicit empty permission list: any caller, a chat-only user included, can then call the tool.</summary>
    public bool NoPermissionRequired { get; init; }

    /// <summary>Short user-facing activity label shown in chat while the tool runs, with <c>${parameter}</c> placeholders; <c>null</c> (none set, or a tool saved before this existed) means the chat falls back to a generic label. Survives re-discovery.</summary>
    public string? Annotation { get; init; }

    /// <summary>Where a call runs: inside the model turn (<see cref="ToolExecutionMode.Inline"/>, also what a tool saved before this existed reads as) or as a durable background action (<see cref="ToolExecutionMode.Background"/>). Survives re-discovery.</summary>
    public ToolExecutionMode ExecutionMode { get; init; } = ToolExecutionMode.Inline;
}
