namespace Lari.AI.Core.Placeholders.Domain;

/// <summary>
/// A tenant-defined placeholder: a name whose value is filled in wherever <c>${{name}}</c> references appear in agent text. The value comes from a fixed text, an environment variable or the result of a tool, depending on <see cref="Source"/>.
/// </summary>
public sealed record PlaceholderDefinition
{
    /// <summary>
    /// The placeholder name. It must not be a reserved system name (see <see cref="PlaceholderValidation"/>).
    /// </summary>
    public required string Name { get; init; }
    /// <summary>What the placeholder is for; <c>null</c> for none.</summary>
    public string? Description { get; init; }
    /// <summary>Where the value comes from. Defaults to <see cref="PlaceholderSourceKind.Fixed"/>.</summary>
    public PlaceholderSourceKind Source { get; init; } = PlaceholderSourceKind.Fixed;
    /// <summary>
    /// The fixed text for <see cref="PlaceholderSourceKind.Fixed"/>, or the variable name for <see cref="PlaceholderSourceKind.EnvironmentVariable"/>. Required for those two sources.
    /// </summary>
    public string? Value { get; init; }
    /// <summary>
    /// Name of the tool whose result is the value. Required for <see cref="PlaceholderSourceKind.ToolResult"/>.
    /// </summary>
    public string? ToolName { get; init; }
    /// <summary>Arguments of the tool call as JSON. Defaults to <c>{}</c>.</summary>
    public string ToolArguments { get; init; } = "{}";
    /// <summary>Value used when the source yields none; <c>null</c> for no default.</summary>
    public string? DefaultValue { get; init; }
    /// <summary>The tenant that owns the placeholder. Empty by default.</summary>
    public string TenantId { get; init; } = string.Empty;
}
