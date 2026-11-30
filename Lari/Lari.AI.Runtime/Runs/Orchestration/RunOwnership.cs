using System.Collections.Concurrent;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Whether this node still owns a run it is processing. The orchestrator that holds the run's lease registers an
/// ownership with <see cref="Begin"/> and marks it lost when the lease cannot be renewed; the runtime looks it up with
/// <see cref="For"/> and then writes no state and no terminal event for the run, because another node may own and be
/// running it by then. It also carries the fencing token of the lease (see <see cref="RunFencing"/>) that the runtime
/// sends with the events it publishes; a store that refuses such a write marks the ownership lost too.
/// </summary>
/// <remarks>
/// The registry (<see cref="RunOwnershipRegistry"/>) is keyed by run id and is local to the process, like the lease it
/// mirrors. It is not an ambient execution-context value on purpose: an async iterator runs each step in the context of
/// whoever advances it, so such a value would be missing from the step that ends the run. The static members use the
/// process-wide <see cref="RunOwnershipRegistry.Default"/>.
/// </remarks>
public sealed class RunOwnership
{
    private static readonly AsyncLocal<RunOwnership?> CurrentOwnership = new();

    private readonly RunOwnershipRegistry _registry;
    private readonly Guid _runId;
    private readonly Action? _onLost;
    private int _lost;

    internal RunOwnership(RunOwnershipRegistry registry, Guid runId, long fencingToken, Action? onLost)
    {
        _registry = registry;
        _runId = runId;
        FencingToken = fencingToken;
        _onLost = onLost;
    }

    /// <summary>
    /// The fencing token of the lease this processing holds, sent with every fenced write. <see cref="RunFencing.Unfenced"/>
    /// (0) when the lock service issues none.
    /// </summary>
    public long FencingToken { get; }

    /// <summary>Registers the ownership of <paramref name="runId"/> in the process-wide registry for the processing that is starting.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="fencingToken">The fencing token of the lease, or <see cref="RunFencing.Unfenced"/>.</param>
    /// <param name="onLost">Called once, by <see cref="MarkLost"/>; the orchestrator passes the cancellation of its processing loop.</param>
    public static RunOwnership Begin(AgentRunId runId, long fencingToken = RunFencing.Unfenced, Action? onLost = null)
        => RunOwnershipRegistry.Default.Begin(runId, fencingToken, onLost);

    /// <summary>The ownership registered for <paramref name="runId"/> in the process-wide registry, if it is being processed here.</summary>
    public static RunOwnership? For(AgentRunId runId) => RunOwnershipRegistry.Default.For(runId);

    /// <summary>
    /// The ownership of the processing that is advancing the run right now. The orchestrator sets it before every step of
    /// the runtime iterator it drives, so the runtime finds the ownership (and the fencing token) of <em>its own</em>
    /// processing even when the registry holds a newer one for the same run id, which is what two processings of one run
    /// in one process (a stalled worker and a new dispatch) look like. Code that no orchestrator drives sees <c>null</c>
    /// and falls back to the registry.
    /// </summary>
    internal static RunOwnership? Current
    {
        get => CurrentOwnership.Value;
        set => CurrentOwnership.Value = value;
    }

    internal bool Is(AgentRunId runId) => _runId == runId.Value;

    /// <summary>True once the lease was lost.</summary>
    public bool IsLost => Volatile.Read(ref _lost) == 1;

    /// <summary>
    /// Records that the lease was lost and stops the processing (the <c>onLost</c> callback given to <see cref="Begin"/>).
    /// Safe to call more than once and from any thread.
    /// </summary>
    public void MarkLost()
    {
        if (Interlocked.Exchange(ref _lost, 1) == 0)
        {
            _onLost?.Invoke();
        }
    }

    /// <summary>Removes the registration when the processing ends. Another registration for the same run is left alone.</summary>
    public void End() => _registry.Remove(_runId, this);
}

/// <summary>
/// The run ownerships of one node (see <see cref="RunOwnership"/>). A host with one orchestrator and one runtime needs
/// nothing: both use <see cref="Default"/>. Register one instance per node to give the orchestrator and the runtime of that
/// node a registry of their own, which is what two nodes simulated inside one process need so that they do not see each
/// other's ownerships.
/// </summary>
public sealed class RunOwnershipRegistry
{
    private readonly ConcurrentDictionary<Guid, RunOwnership> _active = new();

    /// <summary>The registry the static members of <see cref="RunOwnership"/> and every component given no registry use.</summary>
    public static RunOwnershipRegistry Default { get; } = new();

    /// <summary>Registers the ownership of <paramref name="runId"/> for the processing that is starting.</summary>
    public RunOwnership Begin(AgentRunId runId, long fencingToken = RunFencing.Unfenced, Action? onLost = null)
    {
        var ownership = new RunOwnership(this, runId.Value, fencingToken, onLost);
        _active[runId.Value] = ownership;
        return ownership;
    }

    /// <summary>The ownership registered for <paramref name="runId"/>, if it is being processed here.</summary>
    public RunOwnership? For(AgentRunId runId)
        => _active.TryGetValue(runId.Value, out var ownership) ? ownership : null;

    internal void Remove(Guid runId, RunOwnership ownership)
        => _active.TryRemove(new KeyValuePair<Guid, RunOwnership>(runId, ownership));
}
