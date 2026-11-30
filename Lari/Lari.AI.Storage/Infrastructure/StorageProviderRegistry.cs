using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Infrastructure;

/// <summary>
/// Default <see cref="IStorageProviderRegistry"/>: aggregates every
/// <see cref="IObjectStorage"/> registered into the DI container by the
/// provider packages' <c>Add*</c> extension methods. When the same provider
/// name is registered more than once, the last registration wins for both
/// <see cref="TryGet"/> and <see cref="All"/>. Every provider is returned
/// wrapped in a <see cref="PrefixedObjectStorage"/> that applies the provider's
/// <c>BasePath</c> (an empty one still hides the layout marker from listings).
/// </summary>
public sealed class StorageProviderRegistry : IStorageProviderRegistry
{
    private readonly IReadOnlyDictionary<string, IObjectStorage> _byName;

    /// <summary>Creates the registry from the providers, wrapping each with its base path.</summary>
    public StorageProviderRegistry(IEnumerable<IObjectStorage> providers, StorageLayoutOptions options)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(options);

        _byName = providers
            .GroupBy(p => p.ProviderName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (IObjectStorage)new PrefixedObjectStorage(
                    g.Last(),
                    options.GetProvider(g.Key).BasePath,
                    StorageLayoutMarker.FileName),
                StringComparer.OrdinalIgnoreCase);
        All = _byName.Values.ToArray();
    }

    /// <inheritdoc />
    public IReadOnlyCollection<IObjectStorage> All { get; }

    /// <inheritdoc />
    public IObjectStorage? TryGet(string providerName)
        => _byName.TryGetValue(providerName, out var provider) ? provider : null;
}
