using Lari.AI.Core.Tools.Domain;
using System.Reflection;

namespace Lari.AI.Runtime.Tools.Reflection;

/// <summary>
/// Runtime-internal representation of a registered tool that includes reflection metadata
/// for invocation. This type is not part of the Core contracts and must not be used in Core.
/// </summary>
internal sealed record ReflectionToolDefinition(
    string Name,
    string Description,
    string MethodName,
    Type TargetType,
    MethodInfo Method,
    IReadOnlyList<ReflectionToolParameterDefinition> Parameters,
    object? Instance = null)
{
    public string? Annotation { get; init; }
    public ToolRisk Risk { get; init; } = ToolRisk.ReadOnly;
    public bool RequiresApproval { get; init; }
    public ApprovalRequirement? ApprovalRequirement { get; init; }
    public ToolExecutionMode ExecutionMode { get; init; } = ToolExecutionMode.Inline;
    public bool IsIdempotent { get; init; }
    public bool IsPolling { get; init; }
    public bool HideApprovalArguments { get; init; }
    public bool Strict { get; init; }
    public bool AllowCodeCalls { get; init; }
    public IReadOnlyList<string> RequiredRoles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredPermissions { get; init; } = Array.Empty<string>();
    public string? OwnerModule { get; init; }
    public int? MaxConcurrency { get; init; }
    public int? MaxCallsPerMinute { get; init; }
    public int? MaxOutputLines { get; init; }
    public int? MaxOutputCharacters { get; init; }

    /// <summary>JSON Schema of the arguments, generated once from the CLR parameter types.</summary>
    public string InputSchemaJson { get; init; } = "{}";
}

internal sealed record ReflectionToolParameterDefinition(
    string Name,
    string? Description,
    Type ParameterType,
    bool IsRequired,
    object? DefaultValue = null);
