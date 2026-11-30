using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.Samples.ResilientRuns;

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]

namespace Lari.Samples.ResilientRuns.Tests;

/// <summary>
/// Runs the whole example offline, with two in-process nodes over shared in-memory stores (and once more to compare the
/// text). The lease, the cancellation poll and the recovery sweep are scaled down: the lock and the sweep read a manual clock,
/// and the intervals are constructor arguments of a few milliseconds, so the run takes about two seconds.
/// </summary>
public sealed class ResilientRunsFixture : IAsyncLifetime
{
    public ResilientRunsReport Report { get; private set; } = new();

    public string SecondPrinted { get; private set; } = string.Empty;

    public TimeSpan Elapsed { get; private set; }

    public static ResilientRunsSettings Offline() => new() { Environment = _ => null };

    public async ValueTask InitializeAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var started = System.Diagnostics.Stopwatch.StartNew();
        Report = await ResilientRunsApp.RunAsync([], new StringWriter(), Offline(), token);
        started.Stop();
        Elapsed = started.Elapsed;
        var second = await ResilientRunsApp.RunAsync([], new StringWriter(), Offline(), token);
        SecondPrinted = second.Printed;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class ResilientRunsTests(ResilientRunsFixture fixture) : IClassFixture<ResilientRunsFixture>
{
    private ResilientRunsReport Report => fixture.Report;

    [Fact(Timeout = 120000)]
    public void With_two_nodes_contending_for_one_run_exactly_one_processes_it_and_the_other_writes_nothing()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.Equal(AgentRunState.Completed, Report.LeaseRunState);
        Assert.Equal(0, Report.LoserEvents);
        Assert.Equal(0, Report.LoserStateWrites);
        Assert.Equal(0, Report.LoserCheckpointWrites);
        Assert.Equal(0, Report.LoserPublished);
        Assert.Equal(1, Report.LoserLeasesRefused);
        Assert.Equal(1, Report.LeaseTerminalEvents);
        Assert.True(Report.Invariants["lease"].Holds);
    }

    [Fact(Timeout = 120000)]
    public void A_cancel_recorded_on_node_b_ends_the_run_cancelled_on_node_a_with_one_RunCancelled()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.Equal(AgentRunState.Cancelled, Report.CancelRunState);
        Assert.Equal(["node-a"], Report.CancelledPublishedBy);
        Assert.True(Report.Invariants["cancellation"].Holds);
    }

    [Fact(Timeout = 120000)]
    public void A_run_paused_on_node_a_is_approved_and_resumed_on_node_b_and_the_tool_runs_once()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.Equal(AgentRunState.WaitingForApproval, Report.PausedState);
        Assert.Equal(AgentRunState.Completed, Report.ResumedState);
        Assert.Equal("node-b", Report.ResumedOn);
        Assert.Equal(1, Report.ToolExecutions);
        Assert.Contains("Answer: The report was issued.", Report.Printed);
        Assert.Equal(0, Report.DuplicateDispatchEvents);
        Assert.True(Report.Invariants["approval"].Holds);
        Assert.True(Report.CheckpointSequenceAroundDuplicate!.Value.Before > 0);
        Assert.Equal(Report.CheckpointSequenceAroundDuplicate.Value.Before, Report.CheckpointSequenceAroundDuplicate.Value.After);
    }

    [Fact(Timeout = 120000)]
    public void With_node_a_stopped_and_its_lease_expired_the_run_ends_failed_through_recovery_and_a_new_request_completes()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.Contains("Sweep on node-b before the lease expires: run is Running", Report.Printed);
        Assert.Equal(AgentRunState.Failed, Report.AbandonedState);
        Assert.Equal(1, Report.RecoveryTerminalEvents);
        Assert.Equal(0, Report.RedispatchEvents);
        Assert.Equal(AgentRunState.Completed, Report.NewRequestState);
        // The sweep took the lease with a higher fencing token than the stopped node's.
        Assert.True(Report.AbandonedFencingTokens!.Value.Recovery > Report.AbandonedFencingTokens.Value.Stopped);
        // The stopped node comes back and is refused: it publishes nothing, stops by itself, and the run keeps its single
        // terminal event with strictly increasing sequences.
        Assert.Equal(0, Report.ZombieEventsPublished);
        Assert.True(Report.ZombiePublishesRefused >= 1);
        Assert.True(Report.ZombieStopped);
        Assert.True(Report.AbandonedInvariants!.ExactlyOneTerminalEvent);
        Assert.True(Report.AbandonedInvariants.TerminalOrWaiting);
        Assert.True(Report.AbandonedInvariants.SequencesIncrease);
        Assert.True(Report.AbandonedInvariants.Holds);
        Assert.Contains("Invariants hold: True.", Report.Printed.Split("== Step 6")[0].Split("== Step 5")[1]);
    }

    [Fact(Timeout = 120000)]
    public void Under_injected_store_and_bus_failures_every_run_satisfies_the_three_invariants()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.Equal(3, Report.Faults.Count);
        Assert.All(Report.Faults, row =>
        {
            Assert.True(row.Invariants.Holds, row.Name);
            Assert.Equal(AgentRunState.Failed, row.State);
            Assert.Equal(AgentRunEventType.RunFailed, row.Terminal);
            Assert.Equal(1, row.Invariants.TerminalEvents);
        });
    }

    [Fact(Timeout = 120000)]
    public void The_run_finishes_quickly_with_scaled_intervals_and_prints_the_same_text_twice()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.True(fixture.Elapsed < TimeSpan.FromSeconds(15), $"Took {fixture.Elapsed}.");
        Assert.Equal(Report.Printed, fixture.SecondPrinted);
        Assert.Contains("It does not prove behavior across processes.", Report.Printed);
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_refuses_without_its_connection_strings_or_the_confirmation_and_offline_ignores_them()
    {
        var token = TestContext.Current.CancellationToken;
        var missing = await ResilientRunsApp.RunAsync(
            [], new StringWriter(), new ResilientRunsSettings { Environment = name => name == "LARI_SAMPLE_MODE" ? "real" : null }, token);
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("Real mode needs LARI_SAMPLE_REDIS, LARI_SAMPLE_MONGO", missing.Printed);

        var unconfirmed = await ResilientRunsApp.RunAsync(
            [],
            new StringWriter(),
            new ResilientRunsSettings
            {
                Environment = name => name switch
                {
                    "LARI_SAMPLE_MODE" => "real",
                    "LARI_SAMPLE_REDIS" => "redis.invalid",
                    "LARI_SAMPLE_MONGO" => "mongo.invalid",
                    _ => null,
                },
            },
            token);
        Assert.Equal(2, unconfirmed.ExitCode);
        Assert.Contains("Set LARI_SAMPLE_CONFIRM_COST=1 to confirm the cost and run.", unconfirmed.Printed);

        // Offline never reads those variables: the main run used in-memory stores.
        Assert.Contains("Mode: offline", Report.Printed);
        Assert.Contains("Sharing in-memory objects simulates shared durable stores.", Report.Printed);
    }

    [Fact(Timeout = 120000)]
    public void The_invariants_catch_a_second_terminal_event_a_repeated_sequence_and_a_terminal_event_on_a_waiting_run()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var id = AgentRunId.Create();
        var agent = AgentId.Create();

        AgentRunEvent Event(AgentRunEventType type, long sequence) =>
            new(type, type.ToString(), DateTimeOffset.UnixEpoch) { RunId = id, Sequence = sequence };

        AgentRun Run(AgentRunState state) =>
            new AgentRun(id, agent, AgentVersionId.Create(), AgentRunState.Created, "go", "t", DateTimeOffset.UnixEpoch) with { State = state };

        var good = RunInvariants.Check(Run(AgentRunState.Completed), [Event(AgentRunEventType.RunStarted, 1), Event(AgentRunEventType.RunCompleted, 2)]);
        Assert.True(good.Holds);

        var twoTerminals = RunInvariants.Check(Run(AgentRunState.Failed), [Event(AgentRunEventType.RunFailed, 1), Event(AgentRunEventType.RunCompleted, 2)]);
        Assert.False(twoTerminals.ExactlyOneTerminalEvent);

        var repeated = RunInvariants.Check(Run(AgentRunState.Failed), [Event(AgentRunEventType.RunStarted, 2), Event(AgentRunEventType.RunFailed, 2)]);
        Assert.False(repeated.SequencesIncrease);

        var waitingWithTerminal = RunInvariants.Check(Run(AgentRunState.WaitingForApproval), [Event(AgentRunEventType.RunCompleted, 1)]);
        Assert.False(waitingWithTerminal.Holds);

        var running = RunInvariants.Check(Run(AgentRunState.Running), []);
        Assert.False(running.TerminalOrWaiting);
    }
}
