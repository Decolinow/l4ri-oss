using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.ResilientRuns;

/// <summary>Inputs a test substitutes: the environment lookup.</summary>
public sealed class ResilientRunsSettings
{
    /// <summary>Reads an environment variable. Default: the process environment.</summary>
    public Func<string, string?> Environment { get; init; } = System.Environment.GetEnvironmentVariable;
}

/// <summary>One fault row: what was injected and whether the three invariants held.</summary>
/// <param name="Name">The row.</param>
/// <param name="State">The final state of the run.</param>
/// <param name="Invariants">The invariant check.</param>
/// <param name="Terminal">The type of the terminal event published.</param>
public sealed record FaultRowResult(string Name, AgentRunState? State, RunInvariants.Result Invariants, AgentRunEventType? Terminal);

/// <summary>What a run of the example produced, beyond the text it printed. Tests assert on it.</summary>
public sealed class ResilientRunsReport
{
    /// <summary>0 on success, 2 when real mode lacks a variable or the confirmation.</summary>
    public int ExitCode { get; internal set; }

    /// <summary>Everything the example printed.</summary>
    public string Printed { get; internal set; } = string.Empty;

    // Lease
    /// <summary>Events yielded to the node that lost the lease contention.</summary>
    public int LoserEvents { get; internal set; }

    /// <summary>Store writes made by the losing node while it contended for the run.</summary>
    public int LoserStateWrites { get; internal set; }

    /// <summary>Checkpoint writes made by the losing node.</summary>
    public int LoserCheckpointWrites { get; internal set; }

    /// <summary>Events the losing node published.</summary>
    public int LoserPublished { get; internal set; }

    /// <summary>Leases the losing node was refused.</summary>
    public int LoserLeasesRefused { get; internal set; }

    /// <summary>The final state of the contended run.</summary>
    public AgentRunState? LeaseRunState { get; internal set; }

    /// <summary>Terminal events published for the contended run.</summary>
    public int LeaseTerminalEvents { get; internal set; }

    // Cancellation
    /// <summary>The final state of the run cancelled from the other node.</summary>
    public AgentRunState? CancelRunState { get; internal set; }

    /// <summary>The <c>RunCancelled</c> events published for it, and which node published them.</summary>
    public IReadOnlyList<string> CancelledPublishedBy { get; internal set; } = [];

    // Approval
    /// <summary>The state of the run after node-a paused it.</summary>
    public AgentRunState? PausedState { get; internal set; }

    /// <summary>The state after node-b resumed it.</summary>
    public AgentRunState? ResumedState { get; internal set; }

    /// <summary>How many times the approval-gated tool ran.</summary>
    public int ToolExecutions { get; internal set; }

    /// <summary>The node that published the final events of the resumed run.</summary>
    public string? ResumedOn { get; internal set; }

    /// <summary>Events yielded by a duplicate dispatch to the other node after the run completed.</summary>
    public int DuplicateDispatchEvents { get; internal set; }

    /// <summary>The checkpoint's last sequence before and after that duplicate dispatch.</summary>
    public (long Before, long After)? CheckpointSequenceAroundDuplicate { get; internal set; }

    // Abandoned
    /// <summary>The state of the abandoned run after the sweep.</summary>
    public AgentRunState? AbandonedState { get; internal set; }

    /// <summary>The terminal events published for the abandoned run by the sweep.</summary>
    public int RecoveryTerminalEvents { get; internal set; }

    /// <summary>Whether a new dispatch of the failed run did anything.</summary>
    public int RedispatchEvents { get; internal set; }

    /// <summary>Whether a new request, on the other node, completed.</summary>
    public AgentRunState? NewRequestState { get; internal set; }

    /// <summary>Events the stopped node published for the abandoned run after it was brought back (0: it is fenced).</summary>
    public int ZombieEventsPublished { get; internal set; }

    /// <summary>Publications of the stopped node that the shared bus refused for the abandoned run, by fencing token.</summary>
    public int ZombiePublishesRefused { get; internal set; }

    /// <summary>True when the stopped node stopped by itself with <c>RunLeaseLostException</c> once its write was refused.</summary>
    public bool ZombieStopped { get; internal set; }

    /// <summary>The fencing tokens of the two lease holders of the abandoned run: the stopped node's, then the recovery sweep's.</summary>
    public (long Stopped, long Recovery)? AbandonedFencingTokens { get; internal set; }

    /// <summary>The invariants of the abandoned run after the stopped node was brought back.</summary>
    public RunInvariants.Result? AbandonedInvariants { get; internal set; }

    // Faults
    /// <summary>The fault rows.</summary>
    public IReadOnlyList<FaultRowResult> Faults { get; internal set; } = [];

    /// <summary>The invariants of the lease, cancellation and approval runs.</summary>
    public IReadOnlyDictionary<string, RunInvariants.Result> Invariants { get; internal set; } = new Dictionary<string, RunInvariants.Result>();
}

/// <summary>The distributed and resilient runs example.</summary>
public static class ResilientRunsApp
{
    /// <summary>Real mode: the Redis connection string. No default.</summary>
    public const string RedisVariable = "LARI_SAMPLE_REDIS";

    /// <summary>Real mode: the MongoDB connection string. No default.</summary>
    public const string MongoVariable = "LARI_SAMPLE_MONGO";

    private const string Tenant = Cluster.Tenant;

    /// <summary>Runs the example. <paramref name="args"/> may contain <c>--json</c>.</summary>
    public static async Task<ResilientRunsReport> RunAsync(
        string[] args,
        TextWriter output,
        ResilientRunsSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        settings ??= new ResilientRunsSettings();
        var report = new ResilientRunsReport();
        var printed = new StringWriter();
        var tee = new TeeWriter(output, printed);
        var console = new SampleConsole(args, tee);
        var mode = SampleMode.FromEnvironment(settings.Environment);
        console.Banner("Distributed and resilient runs", mode);

        SharedLayer shared;
        if (mode.IsReal)
        {
            string? Read(string name) => settings.Environment(name) is { Length: > 0 } value ? value : null;
            var missing = new[] { RedisVariable, MongoVariable }.Where(name => Read(name) is null).ToList();
            if (missing.Count > 0)
            {
                console.Line("Real mode needs " + string.Join(", ", missing) + " (connection strings, no defaults).");
                report.ExitCode = 2;
                report.Printed = printed.ToString();
                return report;
            }

            console.Line("Real mode writes run, event and lock keys to the Redis you name and creates, then drops, one MongoDB database of its own.");
            console.Line("It is not a paid call, but it writes to shared infrastructure: it needs the confirmation below.");
            if (!mode.TryConfirmCost(tee))
            {
                report.ExitCode = 2;
                report.Printed = printed.ToString();
                return report;
            }

            shared = await SharedLayer.RealAsync(Read(RedisVariable)!, Read(MongoVariable)!, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            shared = SharedLayer.InMemory();
        }

        await using var cluster = await Cluster.CreateAsync(shared).ConfigureAwait(false);
        var scenarios = new Scenarios(cluster, console, report);
        try
        {
            await scenarios.IntroAsync().ConfigureAwait(false);
            await scenarios.LeaseAsync(cancellationToken).ConfigureAwait(false);
            await scenarios.CancellationAsync(cancellationToken).ConfigureAwait(false);
            await scenarios.ApprovalAsync(cancellationToken).ConfigureAwait(false);
            if (!shared.IsReal)
            {
                await scenarios.AbandonedAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                console.Step("Abandoned run recovery");
                console.Line("Not run in real mode: the lease is five minutes of real time. See the guide for the manual procedure.");
            }

            await scenarios.FaultsAsync(cancellationToken).ConfigureAwait(false);
            console.WriteResults();
        }
        finally
        {
            report.Printed = printed.ToString();
        }

        return report;
    }

    private sealed class Scenarios(Cluster cluster, SampleConsole console, ResilientRunsReport report)
    {
        private readonly Dictionary<string, RunInvariants.Result> _invariants = new(StringComparer.Ordinal);

        private IRunStore Runs => cluster.Shared.Runs;

        private async Task<AgentRun?> RunOfAsync(AgentRunId id) => await Runs.GetAsync(id, Tenant, CancellationToken.None).ConfigureAwait(false);

        private static string StateText(AgentRun? run) => run?.State.ToString() ?? "missing";

        private static async Task<List<AgentRunEvent>> DrainAsync(IAsyncEnumerable<AgentRunEvent> events, CancellationToken cancellationToken)
        {
            var list = new List<AgentRunEvent>();
            await foreach (var evt in events.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                list.Add(evt);
            }

            return list;
        }

        private async Task<(Task<List<AgentRunEvent>> Task, ModelGate Gate)> StartHeldAsync(
            Node node, string agent, string gateName, AgentRunId runId, CancellationToken cancellationToken)
        {
            var gate = cluster.Chat.Gate(gateName);
            var task = Task.Run(() => DrainAsync(node.ProcessAsync(runId, Tenant, cancellationToken), cancellationToken), cancellationToken);
            // The model call is in flight: the run is Running and this node holds its lease.
            await gate.Arrived.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            _ = agent;
            return (task, gate);
        }

        public Task IntroAsync()
        {
            console.Step("Two nodes over shared stores");
            console.Line("node-a and node-b are two in-process hosts. They share one object for each durable store:");
            console.Line("  run store, checkpoint store, event bus, cancellation store, step-idempotency store, lock service");
            console.Line(cluster.Shared.IsReal
                ? "In real mode these are Redis (lease, events, cancellation, step idempotency) and MongoDB (runs, checkpoints)."
                : "Sharing in-memory objects simulates shared durable stores. It does not prove behavior across processes.");
            console.Line($"Lease: {Cluster.LeaseDuration.TotalMinutes:0} minutes (a constant of the orchestrator); renewal every {Cluster.RenewalInterval.TotalMilliseconds:0} ms and cancellation poll every {Cluster.CancellationPollInterval.TotalMilliseconds:0} ms (scaled, constructor arguments).");
            console.Line(cluster.Shared.IsReal ? "Clock: real time." : "Clock of the lock and of the recovery sweep: manual, started at the current time.");
            return Task.CompletedTask;
        }

        public async Task LeaseAsync(CancellationToken cancellationToken)
        {
            console.Step("Lease: two nodes try to process one run");
            var runId = await cluster.CreateRunAsync("held-lease", "Process this once.", cancellationToken).ConfigureAwait(false);
            var (winner, gate) = await StartHeldAsync(cluster.A, "held-lease", "lease", runId, cancellationToken).ConfigureAwait(false);
            console.Line("node-a holds the lease and its model call is in flight.");

            var writesBefore = cluster.B.Probe.StateWrites;
            var checkpointsBefore = cluster.B.Probe.CheckpointWrites;
            var loserEvents = await DrainAsync(cluster.B.ProcessAsync(runId, Tenant, cancellationToken), cancellationToken).ConfigureAwait(false);
            report.LoserEvents = loserEvents.Count;
            report.LoserStateWrites = cluster.B.Probe.StateWrites - writesBefore;
            report.LoserCheckpointWrites = cluster.B.Probe.CheckpointWrites - checkpointsBefore;
            report.LoserPublished = cluster.B.Probe.PublishedFor(runId).Count;
            report.LoserLeasesRefused = cluster.B.Probe.LeasesRefused;
            console.Line($"node-b tried the same run: events {loserEvents.Count}, run store writes {report.LoserStateWrites}, checkpoint writes {report.LoserCheckpointWrites}, events published {report.LoserPublished}, lease refused {report.LoserLeasesRefused}.");

            gate.Release();
            var winnerEvents = await winner.ConfigureAwait(false);
            var run = await RunOfAsync(runId).ConfigureAwait(false);
            var invariants = RunInvariants.Check(run, cluster.Log.For(runId).Select(entry => entry.Event).ToList());
            _invariants["lease"] = invariants;
            report.LeaseRunState = run?.State;
            report.LeaseTerminalEvents = invariants.TerminalEvents;
            console.Line($"node-a finished the run: {StateText(run)}, events {winnerEvents.Count}, terminal events on the run {invariants.TerminalEvents}.");
            console.Line($"Invariants hold: {invariants.Holds}.");
            report.Invariants = new Dictionary<string, RunInvariants.Result>(_invariants, StringComparer.Ordinal);
        }

        public async Task CancellationAsync(CancellationToken cancellationToken)
        {
            console.Step("Cancellation recorded by node-b ends the run on node-a");
            var runId = await cluster.CreateRunAsync("held-cancel", "Run until cancelled.", cancellationToken).ConfigureAwait(false);
            var (task, _) = await StartHeldAsync(cluster.A, "held-cancel", "cancel", runId, cancellationToken).ConfigureAwait(false);
            console.Line("node-a is running the run.");
            var cancellation = cluster.B.Services.GetRequiredService<IRunCancellationStore>();
            await cancellation.RequestCancellationAsync(runId, cancellationToken).ConfigureAwait(false);
            console.Line("node-b recorded a cancellation request in the shared store.");
            await task.ConfigureAwait(false);
            var run = await RunOfAsync(runId).ConfigureAwait(false);
            var published = cluster.Log.For(runId);
            var cancelled = published.Where(entry => entry.Event.Type == AgentRunEventType.RunCancelled).Select(entry => entry.Node).ToList();
            var invariants = RunInvariants.Check(run, published.Select(entry => entry.Event).ToList());
            _invariants["cancellation"] = invariants;
            report.CancelRunState = run?.State;
            report.CancelledPublishedBy = cancelled;
            console.Line($"Run state: {StateText(run)}. RunCancelled events: {cancelled.Count} (published by {string.Join(", ", cancelled)}).");
            console.Line($"Invariants hold: {invariants.Holds}.");
            report.Invariants = new Dictionary<string, RunInvariants.Result>(_invariants, StringComparer.Ordinal);
        }

        public async Task ApprovalAsync(CancellationToken cancellationToken)
        {
            console.Step("Approval pause on node-a, approval and resume on node-b");
            var runId = await cluster.CreateRunAsync("approver", "Issue the report.", cancellationToken).ConfigureAwait(false);
            var first = await DrainAsync(cluster.A.ProcessAsync(runId, Tenant, cancellationToken), cancellationToken).ConfigureAwait(false);
            var paused = await RunOfAsync(runId).ConfigureAwait(false);
            report.PausedState = paused?.State;
            var request = first.Single(e => e.Type == AgentRunEventType.ApprovalRequested);
            var callId = JsonSerializer.SerializeToElement(request.Data).GetProperty("toolCallId").GetString()!;
            console.Line($"node-a: {StateText(paused)} after ApprovalRequested; the transcript is in the run's checkpoint (no chat session).");
            console.Line($"Tool executions so far: {cluster.Tools.Issued}.");

            await cluster.B.Runtime.ApproveToolAsync(runId, Tenant, callId, "sample-approver", cancellationToken).ConfigureAwait(false);
            console.Line("node-b recorded the approval.");
            var checkpointBefore = await cluster.Shared.Checkpoints.GetAsync(runId, cancellationToken).ConfigureAwait(false);
            var resumed = await DrainAsync(cluster.B.ProcessAsync(runId, Tenant, cancellationToken), cancellationToken).ConfigureAwait(false);
            var run = await RunOfAsync(runId).ConfigureAwait(false);
            report.ResumedState = run?.State;
            report.ToolExecutions = cluster.Tools.Issued;
            var published = cluster.Log.For(runId);
            report.ResumedOn = published.Last().Node;
            console.Line($"node-b resumed the run from the saved checkpoint: {StateText(run)}, events {resumed.Count}.");
            console.Line($"Tool executions: {cluster.Tools.Issued}. Answer: {string.Concat(resumed.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced).Select(e => e.Message))}");

            var checkpointAfterResume = await cluster.Shared.Checkpoints.GetAsync(runId, cancellationToken).ConfigureAwait(false);
            var duplicate = await DrainAsync(cluster.A.ProcessAsync(runId, Tenant, cancellationToken), cancellationToken).ConfigureAwait(false);
            var checkpointAfterDuplicate = await cluster.Shared.Checkpoints.GetAsync(runId, cancellationToken).ConfigureAwait(false);
            report.DuplicateDispatchEvents = duplicate.Count;
            report.CheckpointSequenceAroundDuplicate = (checkpointAfterResume?.LastSequence ?? -1, checkpointAfterDuplicate?.LastSequence ?? -1);
            _ = checkpointBefore;
            console.Line($"A duplicate dispatch to node-a after completion: events {duplicate.Count}, tool executions still {cluster.Tools.Issued}.");
            console.Line($"Checkpoint last sequence before and after that dispatch: {report.CheckpointSequenceAroundDuplicate!.Value.Before} then {report.CheckpointSequenceAroundDuplicate.Value.After}.");

            var invariants = RunInvariants.Check(run, published.Select(entry => entry.Event).ToList());
            _invariants["approval"] = invariants;
            console.Line($"Invariants hold: {invariants.Holds}.");
            report.Invariants = new Dictionary<string, RunInvariants.Result>(_invariants, StringComparer.Ordinal);
        }

        public async Task AbandonedAsync(CancellationToken cancellationToken)
        {
            console.Step("node-a stops abruptly: the lease expires and recovery fails the run");
            var clock = cluster.Shared.Clock!;
            var runId = await cluster.CreateRunAsync("held-abandon", "This run will be abandoned.", cancellationToken).ConfigureAwait(false);
            using var processing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var (task, gate) = await StartHeldAsync(cluster.A, "held-abandon", "abandon", runId, processing.Token).ConfigureAwait(false);
            var stoppedToken = cluster.A.Probe.LastFencingToken;
            console.Line($"node-a is running the run and holds its lease (fencing token {stoppedToken}).");

            // The node stops: its renewals never come again and its lease is never released.
            cluster.A.Probe.Freeze();
            console.Line("node-a stops (its lease renewals hang; the lease is not released).");

            await cluster.B.Recovery.RecoverAbandonedRunsAsync(cancellationToken).ConfigureAwait(false);
            var before = await RunOfAsync(runId).ConfigureAwait(false);
            console.Line($"Sweep on node-b before the lease expires: run is {StateText(before)} (its heartbeat is fresh, so it is not a candidate).");

            clock.Advance(Cluster.LeaseDuration + TimeSpan.FromMinutes(1));
            console.Line($"The clock moves past the lease ({Cluster.LeaseDuration.TotalMinutes:0} minutes) and the stale threshold.");
            await cluster.B.Recovery.RecoverAbandonedRunsAsync(cancellationToken).ConfigureAwait(false);
            var recovered = await RunOfAsync(runId).ConfigureAwait(false);
            report.AbandonedState = recovered?.State;
            report.AbandonedFencingTokens = (stoppedToken, cluster.B.Probe.LastFencingToken);
            var recoveryEvents = cluster.Log.For(runId).Where(entry => entry.Node == "node-b").Select(entry => entry.Event).ToList();
            report.RecoveryTerminalEvents = recoveryEvents.Count(e => e.Type == AgentRunEventType.RunFailed);
            console.Line($"Sweep on node-b after the lease expired: run is {StateText(recovered)}, RunFailed events published {report.RecoveryTerminalEvents}.");
            console.Line($"The sweep took the lease with fencing token {report.AbandonedFencingTokens.Value.Recovery}, higher than node-a's {stoppedToken}.");

            var redispatch = await DrainAsync(cluster.B.ProcessAsync(runId, Tenant, cancellationToken), cancellationToken).ConfigureAwait(false);
            report.RedispatchEvents = redispatch.Count;
            console.Line($"Dispatching the failed run again does nothing (events {redispatch.Count}): the run is not resumed at an arbitrary step.");
            var fresh = await cluster.CreateRunAsync("quick", "A new request.", cancellationToken).ConfigureAwait(false);
            await DrainAsync(cluster.B.ProcessAsync(fresh, Tenant, cancellationToken), cancellationToken).ConfigureAwait(false);
            var freshRun = await RunOfAsync(fresh).ConfigureAwait(false);
            report.NewRequestState = freshRun?.State;
            console.Line($"A new request on node-b: {StateText(freshRun)}.");

            // The stopped node comes back: a worker that lost its lease must not be able to write to a run that recovery
            // already ended. The recovery sweep took the lease with a higher fencing token, and the stores refuse the old one.
            var beforeRevive = cluster.Log.For(runId).Count;
            var refusedBefore = cluster.A.Probe.PublishesRefused;
            var checkpointBefore = await cluster.Shared.Checkpoints.GetAsync(runId, cancellationToken).ConfigureAwait(false);
            gate.Release();
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            }
            catch (RunLeaseLostException)
            {
                report.ZombieStopped = true;
            }

            cluster.A.Probe.Thaw();
            var published = cluster.Log.For(runId);
            report.ZombieEventsPublished = published.Count - beforeRevive;
            report.ZombiePublishesRefused = cluster.A.Probe.PublishesRefused - refusedBefore;
            var finalRun = await RunOfAsync(runId).ConfigureAwait(false);
            var checkpointAfter = await cluster.Shared.Checkpoints.GetAsync(runId, cancellationToken).ConfigureAwait(false);
            var invariants = RunInvariants.Check(finalRun, published.Select(entry => entry.Event).ToList());
            report.AbandonedInvariants = invariants;
            console.Line($"node-a comes back and its model call goes on: the shared bus refused {report.ZombiePublishesRefused} publish(es) carrying its old fencing token, node-a stopped by itself ({(report.ZombieStopped ? "RunLeaseLostException" : "no exception")}).");
            console.Line($"Events node-a published for the run afterwards: {report.ZombieEventsPublished}. The run is still {StateText(finalRun)}; its checkpoint is {(checkpointBefore?.LastSequence == checkpointAfter?.LastSequence && checkpointBefore?.FencingToken == checkpointAfter?.FencingToken ? "unchanged" : "CHANGED")}.");
            console.Line("Events of the abandoned run in publish order (sequence, type, node):");
            foreach (var entry in published)
            {
                console.Line($"  {entry.Event.Sequence} {entry.Event.Type} {entry.Node}");
            }

            console.Line($"Terminal events on the abandoned run: {invariants.TerminalEvents}. Sequences strictly increase: {invariants.SequencesIncrease}. Invariants hold: {invariants.Holds}.");
        }

        public async Task FaultsAsync(CancellationToken cancellationToken)
        {
            console.Step("Faults: failing stores and a failing bus, three invariants per run");
            var rows = new List<FaultRowResult>();
            var node = cluster.B;

            async Task Row(string name, string agent, Action inject)
            {
                node.Probe.ClearFaults();
                var runId = await cluster.CreateRunAsync(agent, "Go.", cancellationToken).ConfigureAwait(false);
                inject();
                try
                {
                    await DrainAsync(node.ProcessAsync(runId, Tenant, cancellationToken), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    console.Line($"  (the dispatch threw {ex.GetType().Name}; the run is read from the store)");
                }

                node.Probe.ClearFaults();
                var run = await RunOfAsync(runId).ConfigureAwait(false);
                var published = cluster.Log.For(runId).Select(entry => entry.Event).ToList();
                var invariants = RunInvariants.Check(run, published);
                var terminal = published.LastOrDefault(e => e.Type is AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed or AgentRunEventType.RunCancelled)?.Type;
                rows.Add(new FaultRowResult(name, run?.State, invariants, terminal));
                console.Line($"{name}: state {StateText(run)}, terminal event {terminal?.ToString() ?? "none"} x{invariants.TerminalEvents}, sequences increase {invariants.SequencesIncrease}, invariants hold {invariants.Holds}.");
            }

            await Row("event bus fails on a tool event", "fault-tool", () => node.Probe.FailOnPublish(AgentRunEventType.ToolCallCompleted)).ConfigureAwait(false);
            await Row("run store fails on the first completion", "quick", () => node.Probe.FailOnCall(nameof(IRunStore.CompleteAsync), 1)).ConfigureAwait(false);
            await Row("model stream throws", "fault-model", () => { }).ConfigureAwait(false);
            report.Faults = rows;
            console.Line("The faults are decorators over the shared stores (a failing store call, a failing bus publish); the model failure is scripted.");
        }
    }

    private sealed class TeeWriter(TextWriter first, TextWriter second) : TextWriter
    {
        public override System.Text.Encoding Encoding => first.Encoding;

        public override void Write(char value)
        {
            first.Write(value);
            second.Write(value);
        }

        public override void Write(string? value)
        {
            first.Write(value);
            second.Write(value);
        }

        public override void WriteLine(string? value)
        {
            first.WriteLine(value);
            second.WriteLine(value);
        }
    }
}
