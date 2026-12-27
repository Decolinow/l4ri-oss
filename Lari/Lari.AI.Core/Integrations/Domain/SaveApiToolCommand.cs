using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Integrations.Domain;

/// <summary>
/// The definition of a managed API tool to create or update.
/// </summary>
/// <param name="Name">Name given by the administrator.</param>
/// <param name="Description">What the tool does, shown to the model.</param>
/// <param name="HttpMethod">HTTP method of the call.</param>
/// <param name="EndpointTemplate">URL template.</param>
/// <param name="BodyTemplate">Request body template; <c>null</c> sends no body.</param>
/// <param name="ContentType">Media type of the request body; <c>null</c> uses the default.</param>
/// <param name="Headers">Fixed request headers; <c>null</c> for none.</param>
/// <param name="Parameters">Parameters the model can supply; <c>null</c> for none.</param>
/// <param name="IsEnabled">Whether agents can call the tool.</param>
/// <param name="Risk">Risk class of the tool.</param>
/// <param name="RequiresApproval">Whether a call needs an approval.</param>
/// <param name="RequiredRoles">Roles of which the caller needs at least one. <c>null</c> (omitted) means none on a new tool and keeps the stored roles on an update; an empty list removes them.</param>
/// <param name="RequiredPermissions">Permissions the caller needs. <c>null</c> (omitted) requires <c>lari.tools.execute</c> on a new tool and keeps the stored choice on an update; an empty list opens the tool to every caller.</param>
/// <param name="TimeoutSeconds">Seconds to wait for the API to answer. Default 30.</param>
public sealed record SaveApiToolCommand(
    string Name,
    string Description,
    string HttpMethod,
    string EndpointTemplate,
    string? BodyTemplate,
    string? ContentType,
    IReadOnlyDictionary<string, string>? Headers,
    IReadOnlyList<ApiToolParameter>? Parameters,
    bool IsEnabled,
    ToolRisk Risk,
    bool RequiresApproval,
    IReadOnlyList<string>? RequiredRoles,
    IReadOnlyList<string>? RequiredPermissions,
    int TimeoutSeconds = 30)
{
    /// <summary>The managed credential. <c>null</c> keeps the stored one on update; a <c>None</c> type clears it.</summary>
    public ApiToolAuthentication? Authentication { get; init; }

    /// <summary>Activity label with <c>${parameter}</c> placeholders. <c>null</c> (omitted) keeps the stored label on update; an empty or blank string clears it. See <see cref="ToolAnnotationRules"/>.</summary>
    public string? Annotation { get; init; }

    /// <summary>Where a call runs. <c>null</c> (omitted) keeps the stored mode on update and means <see cref="ToolExecutionMode.Inline"/> on create.</summary>
    public ToolExecutionMode? ExecutionMode { get; init; }
}
