using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Integrations.Domain;

/// <summary>
/// A managed HTTP API exposed to agents as a tool.
/// </summary>
/// <param name="Id">Identifier of the tool.</param>
/// <param name="TenantId">Owning tenant.</param>
/// <param name="Name">Name given by the administrator.</param>
/// <param name="ExposedName">Name of the tool as the model sees it.</param>
/// <param name="Description">What the tool does, shown to the model.</param>
/// <param name="HttpMethod">HTTP method of the call.</param>
/// <param name="EndpointTemplate">URL template; parameters are substituted into it.</param>
/// <param name="BodyTemplate">Request body template; <c>null</c> sends no body.</param>
/// <param name="ContentType">Media type of the request body.</param>
/// <param name="Headers">Fixed request headers.</param>
/// <param name="Parameters">Parameters the model can supply.</param>
/// <param name="IsEnabled">Whether agents can call the tool.</param>
/// <param name="Risk">Risk class of the tool.</param>
/// <param name="RequiresApproval">Whether a call needs an approval.</param>
/// <param name="RequiredRoles">Roles of which the caller needs at least one; empty for none.</param>
/// <param name="RequiredPermissions">Permissions the caller needs. An empty list reads as <c>lari.tools.execute</c> unless <c>NoPermissionRequired</c> is set.</param>
/// <param name="TimeoutSeconds">Seconds to wait for the API to answer.</param>
/// <param name="CreatedAt">When the tool was created.</param>
/// <param name="UpdatedAt">When the tool was last updated.</param>
public sealed record ApiToolRecord(
    Guid Id,
    string TenantId,
    string Name,
    string ExposedName,
    string Description,
    string HttpMethod,
    string EndpointTemplate,
    string? BodyTemplate,
    string ContentType,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<ApiToolParameter> Parameters,
    bool IsEnabled,
    ToolRisk Risk,
    bool RequiresApproval,
    IReadOnlyList<string> RequiredRoles,
    IReadOnlyList<string> RequiredPermissions,
    int TimeoutSeconds,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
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

    /// <summary>The managed credential of the tool; <c>null</c> (a tool saved before this existed) means none.</summary>
    public ApiToolAuthentication? Authentication { get; init; }

    /// <summary>Short user-facing activity label shown in chat while the tool runs, with <c>${parameter}</c> placeholders; <c>null</c> (a tool saved before this existed, or none set) means the chat falls back to a generic label.</summary>
    public string? Annotation { get; init; }

    /// <summary>Where a call runs: inside the model turn (<see cref="ToolExecutionMode.Inline"/>, also what a tool saved before this existed reads as) or as a durable background action (<see cref="ToolExecutionMode.Background"/>).</summary>
    public ToolExecutionMode ExecutionMode { get; init; } = ToolExecutionMode.Inline;

    /// <summary>Set when moving a raw credential header into a secret was attempted and failed; the tool is left unchanged.</summary>
    public bool CredentialMigrationFailed { get; init; }
}
