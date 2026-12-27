using System.Collections.Concurrent;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Agents.Application;

public sealed partial class InMemoryAgentRuntime
{
    // The legs this instance is executing now: the active time a run brought into the leg and when the leg started.
    private readonly ConcurrentDictionary<Guid, (TimeSpan Before, long StartedAt)> _activeSegments = new();

    private ActiveSegment BeginActiveSegment(AgentRunId runId, TimeSpan before)
    {
        _activeSegments[runId.Value] = (before, _clock.GetTimestamp());
        return new ActiveSegment(_activeSegments, runId.Value);
    }

    /// <summary>
    /// The run-level duration limit of a leg, armed with the host's limit: what is left of it after the earlier legs. The agent's or
    /// the organization's own limit replaces it with <see cref="ArmDurationLimit"/> once the agent is loaded.
    /// </summary>
    private CancellationTokenSource CreateDurationLimit(TimeSpan before)
    {
        var source = new CancellationTokenSource();
        ArmDurationLimit(source, _runtimeLimits.MaxExecutionDuration, before);
        return source;
    }

    private static void ArmDurationLimit(CancellationTokenSource source, TimeSpan limit, TimeSpan before)
        => source.CancelAfter(limit <= TimeSpan.Zero ? Timeout.InfiniteTimeSpan : before < limit ? limit - before : TimeSpan.Zero);

    /// <summary>The limits of a run of <paramref name="agent"/>: the agent's, never above the organization's, else the host's.</summary>
    private async ValueTask<RuntimeLimits> ResolveRunLimitsAsync(AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
    {
        var settings = _systemSettings is null ? null : await _systemSettings.GetAsync(tenantId, cancellationToken);
        return Lari.AI.Core.Identity.Configuration.TenantRunLimits.Resolve(_runtimeLimits, settings?.RunLimits, agent);
    }

    /// <summary>
    /// The time one call of <paramref name="toolName"/> may take: the agent's limit for the tool, never above the organization's,
    /// else the run's.
    /// </summary>
    private static TimeSpan ToolTimeLimit(AgentDefinition agent, string toolName, RuntimeLimits limits)
        => agent.FindToolLimit(toolName)?.TimeoutSeconds is { } seconds
            ? limits.ToolDurationCeiling is { } ceiling && ceiling < TimeSpan.FromSeconds(seconds) ? ceiling : TimeSpan.FromSeconds(seconds)
            : limits.MaxIndividualToolDuration;

    /// <summary>Stores a checkpoint with the active time of the run so far.</summary>
    private ValueTask SaveCheckpointAsync(AgentRunId runId, ToolCallCheckpoint checkpoint, CancellationToken cancellationToken)
        => _runStore.SetToolCallCheckpointAsync(
            runId,
            _activeSegments.TryGetValue(runId.Value, out var segment)
                ? checkpoint with { ActiveDuration = segment.Before + _clock.GetElapsedTime(segment.StartedAt) }
                : checkpoint,
            cancellationToken);

    private readonly struct ActiveSegment(ConcurrentDictionary<Guid, (TimeSpan Before, long StartedAt)> segments, Guid runId) : IDisposable
    {
        public void Dispose() => segments.TryRemove(runId, out _);
    }
}
