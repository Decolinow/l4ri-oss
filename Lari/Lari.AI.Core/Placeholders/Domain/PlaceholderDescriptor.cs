namespace Lari.AI.Core.Placeholders.Domain;

/// <summary>
/// Read-only metadata for a placeholder that is supplied by the host runtime
/// instead of the tenant-editable placeholder registry.
/// </summary>
public sealed record PlaceholderDescriptor
{
    /// <summary>Placeholder name.</summary>
    public required string Name { get; init; }
    /// <summary>What the placeholder stands for.</summary>
    public required string Description { get; init; }
    /// <summary>The module (or the system runtime) that provides the placeholder.</summary>
    public required string OwnerModule { get; init; }
}
