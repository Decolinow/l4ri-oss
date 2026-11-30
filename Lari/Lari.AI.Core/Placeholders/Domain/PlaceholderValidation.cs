namespace Lari.AI.Core.Placeholders.Domain;

/// <summary>Validation rules and the reserved names of placeholders.</summary>
public static class PlaceholderValidation
{
    /// <summary>
    /// The placeholders the runtime always provides: <c>userId</c>, <c>sessionId</c>, <c>tenantId</c>, <c>runId</c>, <c>agentId</c>, <c>agentName</c>, <c>approvalGranted</c>, <c>utcNow</c>, <c>date</c> and <c>time</c>.
    /// </summary>
    public static readonly IReadOnlyList<PlaceholderDescriptor> SystemDefinitions =
    [
        new() { Name = "userId", Description = "Authenticated user identifier for the current run.", OwnerModule = "System runtime" },
        new() { Name = "sessionId", Description = "Current chat session identifier.", OwnerModule = "System runtime" },
        new() { Name = "tenantId", Description = "Current tenant identifier.", OwnerModule = "System runtime" },
        new() { Name = "runId", Description = "Current agent run identifier.", OwnerModule = "System runtime" },
        new() { Name = "agentId", Description = "Agent definition identifier for the current run.", OwnerModule = "System runtime" },
        new() { Name = "agentName", Description = "Agent definition name for the current run.", OwnerModule = "System runtime" },
        new() { Name = "approvalGranted", Description = "True when the current tool call was approved by a person; false otherwise.", OwnerModule = "System runtime" },
        new() { Name = "utcNow", Description = "Current UTC timestamp in ISO 8601 format.", OwnerModule = "System runtime" },
        new() { Name = "date", Description = "Current date in the runtime context.", OwnerModule = "System runtime" },
        new() { Name = "time", Description = "Current time in the runtime context.", OwnerModule = "System runtime" }
    ];

    /// <summary>The names of <see cref="SystemDefinitions"/> (compared without regard to case).</summary>
    public static readonly IReadOnlySet<string> ReservedSystemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "userId", "sessionId", "tenantId", "runId", "agentId", "agentName", "approvalGranted", "utcNow", "date", "time"
    };

    /// <summary>Whether the name is reserved: a system name or one that starts with <c>defaultAgent.</c>.</summary>
    public static bool IsReserved(string name) =>
        ReservedSystemNames.Contains(name)
        || name.StartsWith("defaultAgent.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Throws <see cref="ArgumentException"/> when the name is blank or reserved, or when the source lacks what it needs (a value for fixed and environment placeholders, a tool name for tool-result placeholders).
    /// </summary>
    public static void EnsureValid(PlaceholderDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Name))
        {
            throw new ArgumentException("Placeholder name is required.", nameof(definition));
        }

        if (IsReserved(definition.Name))
        {
            throw new ArgumentException(
                $"'{definition.Name}' is a reserved system placeholder name and cannot be redefined.",
                nameof(definition));
        }

        switch (definition.Source)
        {
            case PlaceholderSourceKind.Fixed when string.IsNullOrEmpty(definition.Value):
                throw new ArgumentException("Fixed placeholders require a Value.", nameof(definition));
            case PlaceholderSourceKind.EnvironmentVariable when string.IsNullOrEmpty(definition.Value):
                throw new ArgumentException(
                    "Environment variable placeholders require Value to hold the variable name.", nameof(definition));
            case PlaceholderSourceKind.ToolResult when string.IsNullOrWhiteSpace(definition.ToolName):
                throw new ArgumentException("Tool-result placeholders require ToolName.", nameof(definition));
        }
    }
}
