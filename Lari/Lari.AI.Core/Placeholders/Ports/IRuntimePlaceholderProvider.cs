using Lari.AI.Core.Placeholders.Domain;

namespace Lari.AI.Core.Placeholders.Ports;

/// <summary>
/// Resolves host-owned, computed placeholders without making them editable in
/// the tenant placeholder registry.
/// </summary>
public interface IRuntimePlaceholderProvider
{
    /// <summary>
    /// Names exposed by this provider for administrative discovery. The
    /// default keeps third-party providers source-compatible; providers that
    /// participate in the catalog should override it with descriptive
    /// metadata for each name accepted by <see cref="CanResolve"/>.
    /// </summary>
    IReadOnlyList<PlaceholderDescriptor> Descriptors => Array.Empty<PlaceholderDescriptor>();

    /// <summary>Whether the provider resolves the placeholder with this name.</summary>
    bool CanResolve(string name);

    /// <summary>Returns the value of the placeholder, or <c>null</c> when it has none.</summary>
    ValueTask<string?> ResolveAsync(
        string name,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken = default);
}
