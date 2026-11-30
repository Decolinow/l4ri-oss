using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;

namespace Lari.AI.Runtime.Providers.Infrastructure.InMemory;

/// <summary>A provider store that keeps configurations in memory, for a single process.</summary>
public sealed class InMemoryProviderStore : IProviderStore
{
    private readonly Dictionary<string, ProviderConfiguration> _providers = new();

    // Requests run concurrently against one store; every access to the dictionary holds the lock.
    private readonly object _gate = new();

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ProviderConfiguration>> ListAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return new ValueTask<IReadOnlyList<ProviderConfiguration>>(_providers.Values.ToList());
        }
    }

    /// <inheritdoc />
    public ValueTask<ProviderConfiguration?> GetAsync(string name, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _providers.TryGetValue(name, out var config);
            return new ValueTask<ProviderConfiguration?>(config);
        }
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(ProviderConfiguration config, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _providers[config.Name] = config;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DeleteAsync(string name, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _providers.Remove(name);
        }

        return ValueTask.CompletedTask;
    }
}
