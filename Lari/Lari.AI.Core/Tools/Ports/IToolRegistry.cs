using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>Gives a tool method its name.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ToolNameAttribute(string name) : Attribute
{
    /// <summary>The tool name.</summary>
    public string Name { get; } = name;
}

/// <summary>Supplies the statements a person makes to approve a tool, for <see cref="LariToolAttribute.ApprovalRequirement"/>.</summary>
public interface IApprovalRequirementSource
{
    /// <summary>The requirement of the tool.</summary>
    ApprovalRequirement Requirement { get; }
}

/// <summary>Marks a method as a tool and sets its name, risk and limits.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class LariToolAttribute : Attribute
{
    /// <summary>Tool name; <c>null</c> derives it from the method.</summary>
    public string? Name { get; set; }
    /// <summary>Optional user-facing activity label; supports <c>${parameterName}</c> placeholders.</summary>
    public string? Annotation { get; set; }
    /// <summary>Risk class. Defaults to <see cref="ToolRisk.ReadOnly"/>.</summary>
    public ToolRisk Risk { get; set; } = ToolRisk.ReadOnly;
    /// <summary>Whether a call needs an approval. Default <c>false</c>.</summary>
    public bool RequiresApproval { get; set; }

    /// <summary>
    /// A type with a parameterless constructor that implements <see cref="IApprovalRequirementSource"/>, for a tool whose approval
    /// needs statements from a person; <c>null</c> for a plain yes or no.
    /// </summary>
    public Type? ApprovalRequirement { get; set; }

    /// <summary>
    /// <see cref="ToolExecutionMode.Background"/> records each call as a durable background action and returns its id to the model at
    /// once; the default <see cref="ToolExecutionMode.Inline"/> runs the call inside the model turn.
    /// </summary>
    public ToolExecutionMode ExecutionMode { get; set; } = ToolExecutionMode.Inline;

    /// <summary>True when the tool may safely run twice with the same effect, which lets a background action be retried.</summary>
    public bool Idempotent { get; set; }

    /// <summary>
    /// True for a tool the model is meant to call again and again with the same arguments while it waits for something to change
    /// (the status of a job, a queue length). The runtime does not count its identical calls toward the repeated-call stop, which
    /// otherwise ends a run on the third identical call in a row. The other limits (iterations, tool calls) still apply.
    /// </summary>
    public bool Polling { get; set; }

    /// <summary>
    /// True when the arguments of the tool are sensitive as a whole: an approver sees the one-line summary but never the arguments
    /// object. By default the redacted arguments are shown to the people allowed to decide a call.
    /// </summary>
    public bool HideApprovalArguments { get; set; }

    /// <summary>Asks the provider to guarantee arguments that match the schema (<see cref="ToolDescriptor.Strict"/>).</summary>
    public bool Strict { get; set; }

    /// <summary>Releases the tool to calls made from code (<see cref="ToolDescriptor.AllowCodeCalls"/>).</summary>
    public bool AllowCodeCalls { get; set; }

    /// <summary>Roles of which the caller needs at least one.</summary>
    public string[] RequiredRoles { get; set; } = Array.Empty<string>();
    /// <summary>Permissions the caller needs.</summary>
    public string[] RequiredPermissions { get; set; } = Array.Empty<string>();

    /// <summary>Calls of this tool that may run at once per tenant (in one process); 0 is unlimited.</summary>
    public int MaxConcurrency { get; set; }

    /// <summary>Calls of this tool that may start per minute per tenant (in one process); 0 is unlimited.</summary>
    public int MaxCallsPerMinute { get; set; }

    /// <summary>Lines of the result kept inline; 0 uses the default (200).</summary>
    public int MaxOutputLines { get; set; }

    /// <summary>Characters of the result kept inline, never above the run's budget; 0 uses the run's budget.</summary>
    public int MaxOutputCharacters { get; set; }

    /// <summary>Creates the attribute with a name derived from the method.</summary>
    public LariToolAttribute() { }
    /// <summary>Creates the attribute with the given tool name.</summary>
    public LariToolAttribute(string name) => Name = name;
}

/// <summary>Lists and describes the tools available to agents.</summary>
public interface IToolRegistry
{
    /// <summary>Lists the tools that match the query.</summary>
    ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tenant-scoped listing. Registries that tag tools with an <see cref="ToolDescriptor.OwnerModule"/> must exclude
    /// tools whose owning module is disabled for <paramref name="tenantId"/>. Every registry declares this method
    /// explicitly, so none can leak tools across tenants by forgetting an override. A registry whose tools
    /// are visible to every tenant by design says so in its implementation.
    /// </summary>
    ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the descriptor of the tool, or <c>null</c> when there is none.</summary>
    ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tenant-scoped descriptor lookup. Registries backed by per-tenant managed tools must resolve
    /// <paramref name="name"/> only among tools visible to <paramref name="tenantId"/>, so that a name collision with
    /// another tenant's tool never surfaces that tenant's description or schema.
    /// </summary>
    ValueTask<ToolDescriptor?> GetDescriptorAsync(
        string name,
        string tenantId,
        CancellationToken cancellationToken = default);
}
