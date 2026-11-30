using Lari.AI.Core.Placeholders.Domain;

namespace Lari.AI.Core.Placeholders.Ports;

/// <summary>Resolves the placeholders of one <see cref="PlaceholderSourceKind"/>.</summary>
public interface IPlaceholderResolver
{
    /// <summary>The kind of placeholder this resolver handles.</summary>
    PlaceholderSourceKind Source { get; }

    /// <summary>Returns the value of the placeholder, or <c>null</c> when it has none.</summary>
    ValueTask<string?> ResolveAsync(
        PlaceholderDefinition definition,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>Replaces the placeholders in a text with their values.</summary>
public interface IPlaceholderTextSubstitutionService
{
    /// <summary>
    /// Returns <paramref name="text"/> with the placeholders it contains substituted. A null text yields an empty one.
    /// </summary>
    ValueTask<string> SubstituteAsync(
        string? text,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken = default);
}
