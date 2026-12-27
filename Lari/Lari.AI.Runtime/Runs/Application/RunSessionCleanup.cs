using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Removes everything the run stores keep for a deleted conversation: the step records, the checkpoints, the artifact records, the run events
/// and the runs themselves, delegated child runs included. A store that is not registered is skipped. The usage ledger is never touched, and
/// the bytes of the artifacts stay in the host's file store.
/// </summary>
public sealed class RunSessionCleanup
{
    private readonly IRunStore? _runs;
    private readonly IAgentRunEventStore? _events;
    private readonly IRunStepIdempotencyStore? _steps;
    private readonly IRunCheckpointStore? _checkpoints;
    private readonly IRunArtifactStore? _artifacts;
    private readonly ILogger<RunSessionCleanup>? _logger;

    /// <summary>Creates the cleanup over the stores a host has; every store is optional.</summary>
    public RunSessionCleanup(
        IRunStore? runs = null,
        IAgentRunEventStore? events = null,
        IRunStepIdempotencyStore? steps = null,
        IRunCheckpointStore? checkpoints = null,
        IRunArtifactStore? artifacts = null,
        ILogger<RunSessionCleanup>? logger = null)
    {
        _runs = runs;
        _events = events;
        _steps = steps;
        _checkpoints = checkpoints;
        _artifacts = artifacts;
        _logger = logger;
    }

    /// <summary>
    /// Deletes the per-run records first (they are found through the runs), then the events and the runs. Each store is attempted even when
    /// another one failed; the first failure is rethrown at the end so the caller can see it and retry.
    /// </summary>
    public Task DeleteSessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return DeleteAsync(tenantId, sessionId, null, cancellationToken);
    }

    /// <summary>
    /// The same cleanup for some runs only (the turns a conversation discarded), in the same order and with the same error handling.
    /// Pass the delegated child runs too.
    /// </summary>
    public Task DeleteRunsAsync(
        string tenantId, IReadOnlyList<Lari.AI.Core.Runs.Domain.AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        return DeleteAsync(tenantId, null, runIds, cancellationToken);
    }

    /// <summary>
    /// Deletes what other stores keep for these runs (step records, checkpoints and artifact records), and neither the runs nor their events.
    /// The age sweep calls it before it removes the runs; a failure is thrown, so the runs stay and the next sweep finds them again.
    /// </summary>
    public async Task DeleteRunRecordsAsync(
        string tenantId, IReadOnlyList<Lari.AI.Core.Runs.Domain.AgentRunId> runIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        if (runIds.Count == 0) return;
        if (_steps is not null) await _steps.DeleteByRunsAsync(runIds, cancellationToken).ConfigureAwait(false);
        if (_checkpoints is not null) await _checkpoints.DeleteByRunsAsync(runIds, cancellationToken).ConfigureAwait(false);
        if (_artifacts is not null && !string.IsNullOrWhiteSpace(tenantId))
        {
            await _artifacts.DeleteByRunsAsync(tenantId, runIds, cancellationToken).ConfigureAwait(false);
        }
    }

    // Either the whole session (its runs are listed here) or the given runs.
    private async Task DeleteAsync(
        string tenantId, string? sessionId, IReadOnlyList<Lari.AI.Core.Runs.Domain.AgentRunId>? only, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        List<Exception>? failures = null;

        async Task Attempt(string what, Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger?.LogWarning(exception, "Could not delete the {What} of session {SessionId}.", what, sessionId ?? "(discarded runs)");
                (failures ??= []).Add(exception);
            }
        }

        IReadOnlyList<Lari.AI.Core.Runs.Domain.AgentRunId> runIds = only ?? [];
        if (sessionId is not null && _runs is not null)
        {
            try
            {
                runIds = await _runs.ListRunIdsBySessionAsync(tenantId, sessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger?.LogWarning(exception, "Could not list the runs of session {SessionId}.", sessionId);
                (failures ??= []).Add(exception);
            }
        }

        if (runIds.Count > 0)
        {
            if (_steps is not null) await Attempt("run steps", async () => await _steps.DeleteByRunsAsync(runIds, cancellationToken));
            if (_checkpoints is not null) await Attempt("run checkpoints", async () => await _checkpoints.DeleteByRunsAsync(runIds, cancellationToken));
            if (_artifacts is not null) await Attempt("run artifact records", async () => await _artifacts.DeleteByRunsAsync(tenantId, runIds, cancellationToken));
        }

        if (_events is not null) await Attempt("run events", async () => _ = sessionId is null
            ? await _events.DeleteByRunsAsync(tenantId, runIds, cancellationToken)
            : await _events.DeleteBySessionAsync(tenantId, sessionId, cancellationToken));
        if (_runs is not null) await Attempt("runs", async () => _ = sessionId is null
            ? await _runs.DeleteByRunsAsync(tenantId, runIds, cancellationToken)
            : await _runs.DeleteBySessionAsync(tenantId, sessionId, cancellationToken));

        if (failures is { Count: > 0 })
        {
            throw failures.Count == 1 ? failures[0] : new AggregateException(failures);
        }
    }
}
