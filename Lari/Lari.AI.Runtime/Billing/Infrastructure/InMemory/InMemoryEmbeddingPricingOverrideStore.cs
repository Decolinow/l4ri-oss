using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Billing.Infrastructure.InMemory;

/// <summary>
/// In-memory <see cref="IEmbeddingPricingOverrideStore"/>. Follows
/// the same "persisted as an in-process singleton" precedent as
/// <c>InMemoryRagPolicyStore</c>; can optionally be seeded at construction
/// (e.g. from <c>EmbeddingPricingBinder.Bind</c>) so existing config-file
/// overrides keep working after the switch to dynamic CRUD.
/// </summary>
public sealed class InMemoryEmbeddingPricingOverrideStore : IEmbeddingPricingOverrideStore
{
    private readonly ConcurrentDictionary<Guid, EmbeddingPricingOverride> _overrides = new();

    /// <summary>Creates the store, optionally with the overrides in <paramref name="seed"/>.</summary>
    public InMemoryEmbeddingPricingOverrideStore(
        IEnumerable<EmbeddingPricingOverride>? seed = null)
    {
        foreach (var pricingOverride in seed ?? [])
        {
            _overrides[pricingOverride.Id] = pricingOverride;
        }
    }

    /// <inheritdoc />
    public Task<EmbeddingPricingOverride?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            _overrides.TryGetValue(id, out var pricingOverride) ? pricingOverride : null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<EmbeddingPricingOverride>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<EmbeddingPricingOverride>>(
            _overrides.Values
                .OrderBy(pricingOverride => pricingOverride.Provider, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pricingOverride => pricingOverride.ModelName, StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    /// <inheritdoc />
    public Task UpsertAsync(
        EmbeddingPricingOverride pricingOverride,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(pricingOverride);
        lock (_overrides)
        {
            // Same store-level guard as the Mongo unique index and the Postgres
            // unique constraint: one override per provider/model pair.
            var duplicate = _overrides.Values.Any(existing =>
                existing.Id != pricingOverride.Id
                && string.Equals(existing.Provider, pricingOverride.Provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.ModelName, pricingOverride.ModelName, StringComparison.OrdinalIgnoreCase));
            if (duplicate)
            {
                throw new InvalidOperationException(
                    "An override for this provider and model already exists.");
            }

            _overrides[pricingOverride.Id] = pricingOverride;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_overrides.TryRemove(id, out _));
    }
}
