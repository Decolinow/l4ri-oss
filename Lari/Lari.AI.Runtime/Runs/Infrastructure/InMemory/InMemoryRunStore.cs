using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Runs.Infrastructure.InMemory;

/// <summary>
/// Retention settings for <see cref="InMemoryRunStore"/>.
/// </summary>
public sealed class InMemoryRunStoreOptions
{
    /// <summary>Default for <see cref="MaxTerminalRuns"/>.</summary>
    public const int DefaultMaxTerminalRuns = 10_000;

    /// <summary>
    /// Maximum number of runs in a terminal state (Completed, Failed, Cancelled, TimedOut) kept in memory.
    /// When exceeded, the terminal runs with the oldest <c>CompletedAt</c> (falling back to <c>CreatedAt</c>)
    /// are evicted. Runs that are not terminal are never evicted, whatever their count. Must be zero or greater.
    /// </summary>
    public int MaxTerminalRuns { get; init; } = DefaultMaxTerminalRuns;
}

/// <summary>
/// Process-local <see cref="IRunStore"/> for single-node and development hosting. Every write enforces
/// <see cref="AgentRunTransitions"/>. Terminal runs are bounded by <see cref="InMemoryRunStoreOptions.MaxTerminalRuns"/>
/// so a long-lived process does not grow without limit; once an evicted run is gone, <see cref="GetAsync"/> returns null.
/// </summary>
public sealed class InMemoryRunStore : IRunStore
{
    // Capped so a long-lived process doesn't grow this without bound.
    // IRunStore has no read method for steps; Mongo's AppendStepAsync persists them to a durable,
    // externally queryable collection, so nothing in this process reads this copy back.
    internal const int MaxRetainedSteps = 10_000;

    // Keyed by run id; each update is an atomic compare-and-swap on the current value.
    private readonly ConcurrentDictionary<Guid, AgentRun> _runs = new();
    private readonly ConcurrentQueue<RunStep> _steps = new();
    private readonly object _evictionLock = new();
    private readonly int _maxTerminalRuns;
    private int _stepCount;

    /// <summary>Creates the store with the options.</summary>
    public InMemoryRunStore(InMemoryRunStoreOptions? options = null)
    {
        var effective = options ?? new InMemoryRunStoreOptions();
        if (effective.MaxTerminalRuns < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                effective.MaxTerminalRuns,
                "MaxTerminalRuns must be zero or greater.");
        }

        _maxTerminalRuns = effective.MaxTerminalRuns;
    }

    /// <summary>Test-only visibility into the retained step count; there is no production read path.</summary>
    internal int StepCountForTests => _stepCount;

    /// <summary>Test-only visibility into the number of retained runs.</summary>
    internal int RunCountForTests => _runs.Count;

    /// <inheritdoc />
    public ValueTask CreateAsync(AgentRun run, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _runs[run.Id.Value] = run;
        if (AgentRunTransitions.IsTerminal(run.State))
        {
            TrimTerminalRuns();
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<AgentRun?> GetAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _runs.TryGetValue(runId.Value, out var run) && HasTenant(run, tenantId) ? run : null);
    }

    /// <inheritdoc />
    public ValueTask<RunSearchPage> SearchAsync(RunSearchQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        // The snapshot of the dictionary is one consistent read; a run that arrives while the page is built lands on a later page.
        var matching = _runs.Values.Where(run => RunSearchRules.Matches(run, query)).ToArray();
        var ordered = RunSearchRules.Order(matching, query.Sort).AsEnumerable();
        if (query.Cursor is { } cursor) ordered = ordered.Where(run => RunSearchRules.IsAfter(run, cursor));

        var limit = query.EffectiveLimit;
        var window = ordered.Take(limit + 1).ToArray();
        var items = window.Length > limit ? window[..limit] : window;
        var next = window.Length > limit ? RunSearchCursor.After(items[^1], query.Sort) : null;

        RunCount? count = query.Count switch
        {
            RunCountMode.Exact => new RunCount(
                Math.Min(matching.Length, RunSearchQuery.ExactCountCap), matching.Length >= RunSearchQuery.ExactCountCap, false),
            RunCountMode.Estimate => new RunCount(
                Math.Min(matching.Length, RunSearchQuery.EstimateCap), matching.Length >= RunSearchQuery.EstimateCap, true),
            _ => null
        };
        return ValueTask.FromResult(new RunSearchPage(items, next, count));
    }

    /// <inheritdoc />
    public ValueTask<RunFilterChoices> GetFilterChoicesAsync(RunFilterChoicesQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var top = Math.Clamp(query.Top, 1, 1000);
        var prefix = string.IsNullOrWhiteSpace(query.AgentNamePrefix) ? null : query.AgentNamePrefix.Trim();
        var owners = query.OwnerUserIds?.ToHashSet(StringComparer.Ordinal);
        var runs = _runs.Values
            .Where(run => HasTenant(run, query.TenantId)
                && (query.CreatedFrom is not { } from || run.CreatedAt >= from)
                && (query.CreatedTo is not { } to || run.CreatedAt < to))
            .ToArray();

        // The agent name prefix narrows the agents list and the owner ids narrow the owners list, each for its own type-ahead box.
        var agents = runs
            .Where(run => prefix is null || (run.AgentName?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ?? false))
            .GroupBy(run => run.AgentId.Value)
            .Select(group => new RunAgentChoice(
                group.Key,
                group.Select(run => run.AgentName).Where(name => name is not null).Max(StringComparer.Ordinal),
                group.Count()))
            .OrderByDescending(choice => choice.Runs).ThenBy(choice => choice.AgentId)
            .Take(top + 1).ToArray();
        var users = runs
            .Where(run => run.UserId.Length > 0 && (owners is null || owners.Contains(run.UserId)))
            .GroupBy(run => run.UserId, StringComparer.Ordinal)
            .Select(group => new RunOwnerChoice(group.Key, group.Count()))
            .OrderByDescending(choice => choice.Runs).ThenBy(choice => choice.UserId, StringComparer.Ordinal)
            .Take(top + 1).ToArray();
        return ValueTask.FromResult(new RunFilterChoices(
            agents.Take(top).ToArray(), users.Take(top).ToArray(), agents.Length > top, users.Length > top));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<Guid, int>> CountChildRunsAsync(
        string tenantId,
        IReadOnlyCollection<AgentRunId> parentRunIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var wanted = parentRunIds.Select(id => id.Value).ToHashSet();
        IReadOnlyDictionary<Guid, int> counts = wanted.Count == 0
            ? new Dictionary<Guid, int>()
            : _runs.Values
                .Where(run => HasTenant(run, tenantId) && run.ParentRunId is { } parent && wanted.Contains(parent.Value))
                .GroupBy(run => run.ParentRunId!.Value)
                .ToDictionary(group => group.Key, group => group.Count());
        return ValueTask.FromResult(counts);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentRun>> ListByStateAsync(
        string tenantId,
        AgentRunState state,
        string? userId,
        int limit,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "limit must be greater than zero.");
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset), "offset must not be negative.");

        IReadOnlyList<AgentRun> result = _runs.Values
            .Where(run => HasTenant(run, tenantId)
                && run.State == state
                && (userId is null || run.UserId.Equals(userId, StringComparison.Ordinal)))
            .OrderByDescending(run => run.CreatedAt)
            .ThenByDescending(run => run.Id.Value)
            .Skip(offset)
            .Take(limit)
            .ToArray();
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public ValueTask<RunActivityCounts?> CountActivityAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var runs = _runs.Values.ToArray();
        return ValueTask.FromResult<RunActivityCounts?>(new RunActivityCounts(
            runs.LongCount(run => run.State == AgentRunState.Created),
            runs.LongCount(run => run.State == AgentRunState.Queued),
            runs.LongCount(run => run.State == AgentRunState.Running),
            runs.LongCount(run => run.State == AgentRunState.WaitingForApproval),
            runs.LongCount(run => run.State == AgentRunState.WaitingForApproval
                && run.ToolCallCheckpoint is { WaitingForApprovalCallId: not null, ApprovalGranted: null })));
    }

    /// <inheritdoc />
    public ValueTask<int> CountPendingApprovalsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = _runs.Values.Count(run => HasTenant(run, tenantId)
            && run.State == AgentRunState.WaitingForApproval
            && run.ToolCallCheckpoint is { WaitingForApprovalCallId: not null, ApprovalGranted: null });
        return ValueTask.FromResult(count);
    }

    /// <inheritdoc />
    public ValueTask AppendStepAsync(RunStep step, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _steps.Enqueue(step);
        if (Interlocked.Increment(ref _stepCount) > MaxRetainedSteps && _steps.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _stepCount);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask CompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default)
        => await TryCompleteAsync(completion, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public ValueTask<bool> TryCompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!AgentRunTransitions.IsTerminal(completion.FinalState))
        {
            throw new InvalidOperationException(
                $"CompleteAsync requires a terminal state, but {completion.FinalState} was requested.");
        }

        var applied = Transition(
            completion.RunId,
            completion.FinalState,
            existing => existing with
            {
                State = completion.FinalState,
                CompletedAt = completion.CompletedAt,
                ErrorMessage = completion.ErrorMessage,
                FencingToken = RunFencing.Advance(existing.FencingToken, completion.FencingToken)
            },
            fencingToken: completion.FencingToken);
        return ValueTask.FromResult(applied);
    }

    /// <inheritdoc />
    public ValueTask UpdateStateAsync(
        AgentRunId runId,
        AgentRunState state,
        CancellationToken cancellationToken = default,
        AgentRunState? expectedFrom = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Transition(runId, state, existing => existing with { State = state }, expectedFrom);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SetExecutionConfigurationAsync(
        AgentRunId runId,
        AgentRunExecutionMode executionMode,
        string? resolvedChatClientName,
        string? resolvedModelId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Replace(runId, existing => existing with
        {
            ExecutionMode = executionMode,
            ResolvedChatClientName = resolvedChatClientName,
            ResolvedModelId = resolvedModelId
        });
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SetToolCallCheckpointAsync(
        AgentRunId runId,
        ToolCallCheckpoint? checkpoint,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Replace(runId, existing => existing with
        {
            ToolCallCheckpoint = checkpoint,
            HadApproval = existing.HadApproval || RunLabels.IsApprovalCheckpoint(checkpoint)
        });
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask RecordHeartbeatAsync(
        AgentRunId runId,
        DateTimeOffset heartbeatAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Replace(runId, existing => existing with { LastHeartbeatAt = heartbeatAt });
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> TryRecordHeartbeatAsync(
        AgentRunId runId,
        DateTimeOffset heartbeatAt,
        long fencingToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (_runs.TryGetValue(runId.Value, out var existing))
        {
            if (RunFencing.IsStale(existing.FencingToken, fencingToken))
            {
                return ValueTask.FromResult(false);
            }

            var updated = existing with
            {
                LastHeartbeatAt = heartbeatAt,
                FencingToken = RunFencing.Advance(existing.FencingToken, fencingToken)
            };
            if (_runs.TryUpdate(runId.Value, updated, existing))
            {
                break;
            }
        }

        return ValueTask.FromResult(true);
    }

    /// <inheritdoc />
    public ValueTask<bool> TryDecideToolCallAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        bool approved,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (_runs.TryGetValue(runId.Value, out var existing))
        {
            if (!HasTenant(existing, tenantId))
            {
                return ValueTask.FromResult(false);
            }

            var checkpoint = existing.ToolCallCheckpoint;
            if (existing.State != AgentRunState.WaitingForApproval
                || checkpoint is null
                || !string.Equals(
                    checkpoint.WaitingForApprovalCallId,
                    toolCallId,
                    StringComparison.Ordinal)
                || checkpoint.ApprovalGranted.HasValue)
            {
                return ValueTask.FromResult(false);
            }

            var decided = checkpoint with
            {
                ApprovalGranted = approved,
                ApprovalReason = reason
            };
            if (_runs.TryUpdate(
                    runId.Value,
                    existing with { ToolCallCheckpoint = decided },
                    existing))
            {
                return ValueTask.FromResult(true);
            }
        }

        return ValueTask.FromResult(false);
    }

    private static bool HasTenant(AgentRun run, string tenantId)
        => string.Equals(run.TenantId, tenantId, StringComparison.Ordinal);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentRun>> ListStaleByStateAsync(
        AgentRunState state,
        DateTimeOffset heartbeatBefore,
        AgentRunId? afterRunId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "limit must be greater than zero.");
        }

        IReadOnlyList<AgentRun> matches = _runs.Values
            .Where(run => run.State == state
                && (afterRunId is null || run.Id.Value.CompareTo(afterRunId.Value) > 0)
                && (run.LastHeartbeatAt ?? run.CreatedAt) < heartbeatBefore)
            .OrderBy(run => run.Id.Value)
            .Take(limit)
            .ToArray();
        return ValueTask.FromResult(matches);
    }

    /// <summary>
    /// Applies a state change under the lifecycle rules. Re-applying the current state is a no-op,
    /// an illegal transition throws, and a missing run is ignored.
    /// </summary>
    private bool Transition(
        AgentRunId runId,
        AgentRunState next,
        Func<AgentRun, AgentRun> change,
        AgentRunState? expectedFrom = null,
        long fencingToken = RunFencing.Unfenced)
    {
        while (_runs.TryGetValue(runId.Value, out var existing))
        {
            // The fence comes first: a worker that was replaced is refused, not told about a state it must not touch.
            if (RunFencing.IsStale(existing.FencingToken, fencingToken))
            {
                return false;
            }

            if (expectedFrom is { } expected && existing.State != expected)
            {
                throw new InvalidOperationException(
                    $"Run {runId.Value} is in {existing.State}, not in the expected {expected}; transition to {next} refused.");
            }

            if (existing.State == next)
            {
                return true;
            }

            if (!AgentRunTransitions.CanTransition(existing.State, next))
            {
                throw new InvalidOperationException(
                    $"Run {runId.Value} cannot transition from {existing.State} to {next}.");
            }

            if (_runs.TryUpdate(runId.Value, change(existing), existing))
            {
                if (AgentRunTransitions.IsTerminal(next))
                {
                    TrimTerminalRuns();
                }

                return true;
            }
        }

        return true;
    }

    private void Replace(AgentRunId runId, Func<AgentRun, AgentRun> change)
    {
        while (_runs.TryGetValue(runId.Value, out var existing))
        {
            if (_runs.TryUpdate(runId.Value, change(existing), existing))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Evicts the oldest terminal runs once more than <see cref="InMemoryRunStoreOptions.MaxTerminalRuns"/>
    /// are retained. Active runs are never removed.
    /// </summary>
    private void TrimTerminalRuns()
    {
        if (_runs.Count <= _maxTerminalRuns)
        {
            return;
        }

        lock (_evictionLock)
        {
            var terminal = _runs.Values
                .Where(run => AgentRunTransitions.IsTerminal(run.State))
                .OrderBy(run => run.CompletedAt ?? run.CreatedAt)
                .ToList();
            var excess = terminal.Count - _maxTerminalRuns;
            for (var index = 0; index < excess; index++)
            {
                var candidate = terminal[index];
                _runs.TryRemove(new KeyValuePair<Guid, AgentRun>(candidate.Id.Value, candidate));
            }
        }
    }
}
