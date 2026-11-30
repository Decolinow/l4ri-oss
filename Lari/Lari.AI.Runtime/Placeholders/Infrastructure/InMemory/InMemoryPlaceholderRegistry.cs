using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;

/// <summary>A placeholder registry that keeps definitions in memory, for a single process.</summary>
public sealed class InMemoryPlaceholderRegistry : IPlaceholderRegistry
{
    private readonly ConcurrentDictionary<(string TenantId, string Name), PlaceholderDefinition> _definitions = new();

    /// <summary>Creates the registry, optionally with definitions.</summary>
    public InMemoryPlaceholderRegistry(IEnumerable<PlaceholderDefinition>? seed = null)
    {
        foreach (var definition in seed ?? [])
        {
            PlaceholderValidation.EnsureValid(definition);
            _definitions[Key(definition.TenantId, definition.Name)] = definition;
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<PlaceholderDefinition>> ListAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, PlaceholderDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var definition in _definitions.Values.Where(d => d.TenantId.Length == 0))
        {
            merged[definition.Name] = definition;
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            foreach (var definition in _definitions.Values.Where(d => d.TenantId == tenantId))
            {
                merged[definition.Name] = definition;
            }
        }

        return new ValueTask<IReadOnlyList<PlaceholderDefinition>>(merged.Values.ToList());
    }

    /// <inheritdoc />
    public ValueTask<PlaceholderDefinition?> GetAsync(
        string name, string tenantId, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(tenantId)
            && _definitions.TryGetValue(Key(tenantId, name), out var tenantScoped))
        {
            return new ValueTask<PlaceholderDefinition?>(tenantScoped);
        }

        _definitions.TryGetValue(Key(string.Empty, name), out var global);
        return new ValueTask<PlaceholderDefinition?>(global);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(PlaceholderDefinition definition, CancellationToken cancellationToken = default)
    {
        PlaceholderValidation.EnsureValid(definition);
        _definitions[Key(definition.TenantId, definition.Name)] = definition;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> RemoveAsync(string name, string tenantId, CancellationToken cancellationToken = default)
        => new(_definitions.TryRemove(Key(tenantId, name), out _));

    private static (string, string) Key(string tenantId, string name) => (tenantId, name.ToLowerInvariant());
}
