using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Publishes the <see cref="AgentRunEventType.ApprovalDecided"/> run event when a person approves or rejects a tool call a run was
/// waiting on. The decision may arrive on a replica that is not the one that executed the run (and that will start the resume), so
/// the event is numbered by the run's <see cref="IRunEventSequenceAllocator"/> (shared on a replicated host) above everything the bus
/// and the event history already hold, the same way <c>BackgroundActionNotifier</c> numbers its events. A failure to publish is logged and
/// never changes the decision: the checkpoint is the source of truth, the event is its notification.
/// </summary>
public sealed class ApprovalDecisionNotifier(
    IRunEventBus eventBus,
    IAgentRunEventStore? eventStore = null,
    TimeProvider? clock = null,
    ILogger<ApprovalDecisionNotifier>? logger = null,
    IRunEventSequenceAllocator? sequenceAllocator = null,
    IRunStore? runStore = null)
{
    private readonly IRunEventSequenceAllocator _sequenceAllocator = sequenceAllocator ?? new LocalRunEventSequenceAllocator();
    private readonly SemaphoreSlim _sequenceGate = new(1, 1);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Publishes the decision of <paramref name="toolCallId"/> on the stream of the run's root run.</summary>
    /// <param name="run">The run that was waiting (its root run owns the stream a nested run's events are projected onto).</param>
    /// <param name="approved">True for an approval, false for a rejection.</param>
    /// <param name="decidedBy">The user who decided, when known.</param>
    /// <param name="reason">The rejection reason, when one was given.</param>
    public async Task PublishAsync(
        AgentRun run,
        string toolCallId,
        bool approved,
        string? decidedBy,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        var decision = approved ? "approved" : "rejected";
        try
        {
            var ownRunId = run.Id;
            var rootId = run.RootRunId ?? run.Id;

            await _sequenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var last = await eventBus.GetLastSequenceAsync(rootId, cancellationToken).ConfigureAwait(false);
                if (eventStore is not null)
                {
                    last = Math.Max(last, await eventStore.GetLastSequenceAsync(rootId, cancellationToken).ConfigureAwait(false));
                }

                // A delegated child has no session of its own: the decision belongs to the conversation of its root run.
                var sessionId = run.SessionId;
                if (sessionId is null && rootId != ownRunId && runStore is not null)
                {
                    sessionId = (await runStore.GetAsync(rootId, run.TenantId, cancellationToken).ConfigureAwait(false))?.SessionId;
                }

                var runEvent = new AgentRunEvent(
                    AgentRunEventType.ApprovalDecided,
                    $"Tool call {toolCallId} {decision}.",
                    _clock.GetUtcNow())
                {
                    RunId = rootId,
                    RootRunId = rootId,
                    SourceRunId = ownRunId == rootId ? null : ownRunId,
                    TenantId = run.TenantId,
                    SessionId = sessionId,
                    Sequence = await _sequenceAllocator.NextAsync(rootId, last, cancellationToken).ConfigureAwait(false),
                    Data = new { toolCallId, decision, decidedBy, reason = approved ? null : reason }
                };
                await eventBus.PublishAsync(runEvent, cancellationToken).ConfigureAwait(false);
                if (eventStore is not null)
                {
                    // The streaming observer appends the same event by id too; storing twice is harmless and keeps the history
                    // complete for a host that has no observer.
                    await eventStore.AppendAsync(runEvent, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _sequenceGate.Release();
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "Could not publish ApprovalDecided for tool call {ToolCallId} of run {RunId}.", toolCallId, run.Id);
        }
    }
}
