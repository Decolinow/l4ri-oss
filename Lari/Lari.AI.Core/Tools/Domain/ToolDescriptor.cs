namespace Lari.AI.Core.Tools.Domain;

/// <summary>
/// The description of a tool as agents see it, with its access and execution rules.
/// </summary>
/// <param name="Name">Tool name the model calls.</param>
/// <param name="Description">What the tool does, shown to the model.</param>
/// <param name="Parameters">The parameters the tool accepts, for display and for schema derivation.</param>
public sealed record ToolDescriptor(
    string Name,
    string Description,
    IReadOnlyList<ToolParameterDescriptor> Parameters)
{
    /// <summary>
    /// Optional user-facing activity label for a tool call. The label is only sent to run events and chat UIs; it is not
    /// included in the model-facing tool description. Replace <c>${parameterName}</c> placeholders with argument values.
    /// </summary>
    public string? Annotation { get; init; }

    /// <summary>
    /// Risk class of the tool. Defaults to <see cref="ToolRisk.ReadOnly"/>. <see cref="ToolRisk.Destructive"/> and <see cref="ToolRisk.Privileged"/> tools always need approval.
    /// </summary>
    public ToolRisk Risk { get; init; } = ToolRisk.ReadOnly;

    /// <summary>
    /// Explicit approval flag set by the tool's author. It is independent of <see cref="Risk"/>; use
    /// <see cref="EffectiveRequiresApproval"/> to decide whether a call needs a human decision.
    /// </summary>
    public bool RequiresApproval { get; init; }

    /// <summary>
    /// True when a call needs approval: either <see cref="RequiresApproval"/> is set, or the risk is
    /// <see cref="ToolRisk.Destructive"/> or <see cref="ToolRisk.Privileged"/>. Approval gates must use this
    /// property so that a high-risk tool cannot run unapproved because its flag was forgotten.
    /// </summary>
    public bool EffectiveRequiresApproval =>
        RequiresApproval || Risk is ToolRisk.Destructive or ToolRisk.Privileged;

    /// <summary>
    /// Whether a call runs inside the model turn (<see cref="ToolExecutionMode.Inline"/>, the default) or is recorded as a durable
    /// background action that returns at once (<see cref="ToolExecutionMode.Background"/>). A background tool always creates an
    /// action: with <see cref="EffectiveRequiresApproval"/> it waits for a human decision, without it the executor runs it right
    /// away. See <c>docs/runtime/background-tools.md</c>.
    /// </summary>
    public ToolExecutionMode ExecutionMode { get; init; } = ToolExecutionMode.Inline;

    /// <summary>
    /// True when running the same call twice has the same effect as running it once, so a background action may be retried
    /// after a failure the tool marks retryable or after a crash. A <see cref="ToolRisk.ReadOnly"/> tool is always retry-safe;
    /// every other tool is at-most-once unless its author sets this. Use <see cref="IsRetrySafe"/> to decide.
    /// </summary>
    public bool IsIdempotent { get; init; }

    /// <summary>True when a background action of this tool may be run again after a failure or an interrupted attempt.</summary>
    public bool IsRetrySafe => IsIdempotent || Risk == ToolRisk.ReadOnly;

    /// <summary>
    /// Whether a call may run at the same time as other calls of the same turn. Defaults to <c>true</c>.
    /// </summary>
    public bool IsParallelSafe { get; init; } = true;
    /// <summary>Longest time a call may run; <c>null</c> uses the host default.</summary>
    public TimeSpan? Timeout { get; init; }
    /// <summary>Roles of which the caller needs at least one; empty for no role requirement.</summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = Array.Empty<string>();
    /// <summary>Permissions the caller needs; empty for no permission requirement.</summary>
    public IReadOnlyList<string> RequiredPermissions { get; init; } = Array.Empty<string>();
    /// <summary>Name of the module that provides the tool; <c>null</c> for a tool no module owns.</summary>
    public string? OwnerModule { get; init; }

    /// <summary>
    /// JSON Schema (object) for the arguments. When null, consumers derive a schema from <see cref="Parameters"/>.
    /// <see cref="Parameters"/> stays populated for display.
    /// </summary>
    public string? InputSchemaJson { get; init; }

    /// <summary>
    /// How many calls of this tool may run at once for one tenant in this process; <c>null</c> (or 0) is unlimited. A call over
    /// the limit is refused at once as <c>rate_limited</c>. With several nodes the effective limit is multiplied by the node count.
    /// </summary>
    public int? MaxConcurrency { get; init; }

    /// <summary>How many calls of this tool may start per minute for one tenant in this process; <c>null</c> (or 0) is unlimited.</summary>
    public int? MaxCallsPerMinute { get; init; }

    /// <summary>
    /// Lines of this tool's result kept inline before the rest is saved to a file; <c>null</c> uses
    /// <see cref="ToolResponseLimits.DefaultMaxLines"/>. A tool may raise it; the character budget of the run still applies.
    /// </summary>
    public int? MaxOutputLines { get; init; }

    /// <summary>
    /// Characters of this tool's result kept inline; <c>null</c> uses the run's budget. It can only lower the run's budget, never
    /// raise it, because that budget protects the model's context window.
    /// </summary>
    public int? MaxOutputCharacters { get; init; }
}

/// <summary>
/// A parameter of a tool.
/// </summary>
/// <param name="Name">Parameter name.</param>
/// <param name="Description">What the parameter means; <c>null</c> for none.</param>
/// <param name="TypeName">Name of the parameter type, for example <c>string</c> or <c>integer</c>.</param>
/// <param name="IsRequired">Whether the model must supply a value.</param>
/// <param name="DefaultValue">Value used when none is supplied; <c>null</c> for no default.</param>
public sealed record ToolParameterDescriptor(
    string Name,
    string? Description,
    string TypeName,
    bool IsRequired,
    object? DefaultValue = null);
