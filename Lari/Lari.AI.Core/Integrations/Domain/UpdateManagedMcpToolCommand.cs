using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Integrations.Domain;

/// <summary>
/// The access settings of one discovered MCP tool.
/// </summary>
/// <param name="IsEnabled">Whether agents can call the tool.</param>
/// <param name="Risk">Risk class of the tool.</param>
/// <param name="RequiresApproval">Whether a call needs an approval.</param>
/// <param name="RequiredRoles">Roles of which the caller needs at least one. <c>null</c> (omitted) keeps the stored roles; an empty list removes them.</param>
/// <param name="RequiredPermissions">Permissions the caller needs. <c>null</c> (omitted) keeps the stored choice; an empty list opens the tool to every caller.</param>
public sealed record UpdateManagedMcpToolCommand(
    bool IsEnabled,
    ToolRisk Risk,
    bool RequiresApproval,
    IReadOnlyList<string>? RequiredRoles,
    IReadOnlyList<string>? RequiredPermissions)
{
    /// <summary>Activity label with <c>${parameter}</c> placeholders. <c>null</c> (omitted) keeps the stored label on update; an empty or blank string clears it. See <see cref="ToolAnnotationRules"/>.</summary>
    public string? Annotation { get; init; }

    /// <summary>Where a call runs. <c>null</c> (omitted) keeps the stored mode on update and means <see cref="ToolExecutionMode.Inline"/> on create.</summary>
    public ToolExecutionMode? ExecutionMode { get; init; }
}
