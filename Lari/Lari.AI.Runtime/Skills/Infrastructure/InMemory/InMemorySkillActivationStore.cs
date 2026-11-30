using System.Collections.Concurrent;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Ports;

namespace Lari.AI.Runtime.Skills.Infrastructure.InMemory;

/// <summary>
/// Process-local activation state, keyed by run. This is the fallback for a
/// single-node host; distributed hosts replace it with a shared adapter such
/// as the Redis implementation.
/// </summary>
public sealed class InMemorySkillActivationStore : ISkillActivationStore
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _activations = new();

    /// <inheritdoc />
    public ValueTask<IReadOnlySet<string>> GetActivatedSkillKeysAsync(
        AgentRunId runId,
        CancellationToken cancellationToken = default)
    {
        IReadOnlySet<string> keys = _activations.TryGetValue(runId.Value, out var activated)
            ? new HashSet<string>(activated.Keys, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return new ValueTask<IReadOnlySet<string>>(keys);
    }

    /// <inheritdoc />
    public ValueTask ActivateAsync(
        AgentRunId runId,
        string skillKey,
        CancellationToken cancellationToken = default)
    {
        var activated = _activations.GetOrAdd(
            runId.Value,
            static _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        activated[skillKey.Trim()] = 0;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ClearAsync(
        AgentRunId runId,
        CancellationToken cancellationToken = default)
    {
        _activations.TryRemove(runId.Value, out _);
        return ValueTask.CompletedTask;
    }
}
