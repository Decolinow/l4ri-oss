using System.Collections.Concurrent;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Infrastructure.InMemory;

/// <summary>
/// In-memory <see cref="IDistributionTargetCatalog"/> populated at startup
/// from the distribution-target-{capability}-{name} module descriptors. Read-only at runtime — targets
/// are only ever added during host composition.
/// </summary>
public sealed class InMemoryDistributionTargetCatalog : IDistributionTargetCatalog
{
    private readonly ConcurrentDictionary<(string Capability, string Name), DistributionTarget> _targets =
        new();

    /// <summary>Adds a target during host composition.</summary>
    /// <param name="target">The target to add, keyed by capability and name (case-sensitive).</param>
    /// <exception cref="InvalidOperationException">A target with the same capability and name already exists, or the target is a second default for its capability (the registration is rolled back).</exception>
    public void Register(DistributionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var key = (target.Capability, target.Name);
        if (!_targets.TryAdd(key, target))
        {
            throw new InvalidOperationException(
                $"A distribution target named '{target.Name}' is already registered for capability '{target.Capability}'.");
        }

        if (target.IsDefault && List(target.Capability).Count(t => t.IsDefault) > 1)
        {
            _targets.TryRemove(key, out _);
            throw new InvalidOperationException(
                $"Capability '{target.Capability}' already has a default distribution target; " +
                "exactly one target per capability may be marked IsDefault.");
        }
    }

    /// <inheritdoc/>
    /// <remarks>The lookup compares capability and name exactly (ordinal, case-sensitive).</remarks>
    public bool TryGet(string capability, string targetName, out DistributionTarget target)
        => _targets.TryGetValue((capability, targetName), out target!);

    /// <inheritdoc/>
    /// <remarks>The capability is matched case-insensitively; returns <see langword="null"/> when none is marked default.</remarks>
    public DistributionTarget? GetDefault(string capability)
        => _targets.Values.FirstOrDefault(t =>
            t.Capability.Equals(capability, StringComparison.OrdinalIgnoreCase) && t.IsDefault);

    /// <inheritdoc/>
    /// <remarks>The capability is matched case-insensitively.</remarks>
    public IReadOnlyList<DistributionTarget> List(string capability)
        => _targets.Values
            .Where(t => t.Capability.Equals(capability, StringComparison.OrdinalIgnoreCase))
            .ToList();
}
