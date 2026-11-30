using System.Collections.Concurrent;
using Lari.AI.Core.Runs.Domain;

namespace Lari.Samples.ResilientRuns;

/// <summary>
/// What one node did to the shared layer. The decorators of the node write here: how many state writes it made, which
/// events it published, which leases it was given or refused, and, for a fault, which call should fail.
/// </summary>
public sealed class NodeProbe(string name, PublishLog log)
{
    private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _failOnNthCall = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<AgentRunEventType, bool> _failOnPublish = new();
    private int _stateWrites;
    private int _checkpointWrites;
    private int _leasesGranted;
    private int _leasesRefused;
    private int _writesRefused;
    private long _lastFencingToken;
    private volatile bool _frozen;

    /// <summary>The node name, <c>node-a</c> or <c>node-b</c>.</summary>
    public string Name { get; } = name;

    /// <summary>Run store writes of this node (create, step, complete, state, configuration, checkpoint, heartbeat, decision).</summary>
    public int StateWrites => Volatile.Read(ref _stateWrites);

    /// <summary>Checkpoint upserts of this node.</summary>
    public int CheckpointWrites => Volatile.Read(ref _checkpointWrites);

    /// <summary>Leases this node was granted.</summary>
    public int LeasesGranted => Volatile.Read(ref _leasesGranted);

    /// <summary>Lease requests this node was refused.</summary>
    public int LeasesRefused => Volatile.Read(ref _leasesRefused);

    /// <summary>The fencing token of the lease this node was granted last (0 when the lock service issues none).</summary>
    public long LastFencingToken => Volatile.Read(ref _lastFencingToken);

    /// <summary>Event publications of this node that the shared bus refused because the node's fencing token was stale.</summary>
    public int PublishesRefused => Volatile.Read(ref _writesRefused);

    /// <summary>True while the node is frozen: its lease renewals hang, as the renewals of a stopped process never come.</summary>
    public bool Frozen => _frozen;

    /// <summary>The events this node published to the shared bus, in order (events whose publish failed are not included).</summary>
    public IReadOnlyList<AgentRunEvent> Published => log.Events.Where(entry => entry.Node == Name).Select(entry => entry.Event).ToList();

    /// <summary>The events this node published for <paramref name="runId"/>.</summary>
    public IReadOnlyList<AgentRunEvent> PublishedFor(AgentRunId runId) => Published.Where(e => e.RunId == runId).ToList();

    /// <summary>Stops this node's lease renewals (they hang until the processing token is cancelled).</summary>
    public void Freeze() => _frozen = true;

    /// <summary>Lets the renewals of this node work again.</summary>
    public void Thaw() => _frozen = false;

    /// <summary>Makes the <paramref name="nthCall"/> call (1-based) of a store member throw an injected failure.</summary>
    public void FailOnCall(string member, int nthCall) => _failOnNthCall[member] = nthCall;

    /// <summary>Makes the next publish of an event of this type throw an injected failure (once).</summary>
    public void FailOnPublish(AgentRunEventType type) => _failOnPublish[type] = true;

    /// <summary>Clears every injected fault and the call counters. Writes and published events stay.</summary>
    public void ClearFaults()
    {
        _calls.Clear();
        _failOnNthCall.Clear();
        _failOnPublish.Clear();
    }

    internal void StateWrite(string member)
    {
        Interlocked.Increment(ref _stateWrites);
        CheckCall(member);
    }

    internal void CheckpointWrite()
    {
        Interlocked.Increment(ref _checkpointWrites);
        CheckCall("UpsertCheckpoint");
    }

    internal void LeaseResult(bool granted, long fencingToken = 0)
    {
        if (granted)
        {
            Volatile.Write(ref _lastFencingToken, fencingToken);
            Interlocked.Increment(ref _leasesGranted);
        }
        else
        {
            Interlocked.Increment(ref _leasesRefused);
        }
    }

    internal void CheckPublish(AgentRunEventType type)
    {
        if (_failOnPublish.TryRemove(type, out _))
        {
            throw new InvalidOperationException("injected failure: the event bus refused " + type);
        }
    }

    internal void RecordPublished(AgentRunEvent runEvent) => log.Add(Name, runEvent);

    internal void RecordRefused(AgentRunEvent runEvent) => Interlocked.Increment(ref _writesRefused);

    private void CheckCall(string member)
    {
        var call = _calls.AddOrUpdate(member, 1, (_, count) => count + 1);
        if (_failOnNthCall.TryGetValue(member, out var nth) && nth == call)
        {
            throw new InvalidOperationException("injected failure: " + member + " call " + call);
        }
    }
}

/// <summary>Every event any node published, in publish order, with the node that published it.</summary>
public sealed class PublishLog
{
    private readonly object _gate = new();
    private readonly List<(string Node, AgentRunEvent Event)> _events = [];

    /// <summary>The published events in publish order.</summary>
    public IReadOnlyList<(string Node, AgentRunEvent Event)> Events
    {
        get
        {
            lock (_gate)
            {
                return _events.ToArray();
            }
        }
    }

    /// <summary>The events of one run in publish order.</summary>
    public IReadOnlyList<(string Node, AgentRunEvent Event)> For(AgentRunId runId) =>
        Events.Where(entry => entry.Event.RunId == runId).ToList();

    internal void Add(string node, AgentRunEvent runEvent)
    {
        lock (_gate)
        {
            _events.Add((node, runEvent));
        }
    }
}
