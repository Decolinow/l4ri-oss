using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.PostgreSql.Runs;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>The run store on PostgreSQL: lifecycle enforcement, concurrent completion, heartbeat, stale paging, approval compare-and-set.</summary>
[Collection("PostgreSQL run tables")]
public sealed class PostgresRunStoreTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_agent_runs, lari_run_steps", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    private static AgentRun NewRun(string tenant = "tenant-1", DateTimeOffset? createdAt = null) =>
        new(AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Created, "input", tenant, createdAt ?? Now);

    private static async Task<AgentRun> RunningAsync(PostgresRunStore store)
    {
        var run = NewRun();
        await store.CreateAsync(run, Ct);
        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, Ct);
        await store.UpdateStateAsync(run.Id, AgentRunState.Running, Ct);
        return run;
    }

    [Fact]
    public async Task Lifecycle_RejectsInvalidAndTerminalTransitionsAndScopesReadsByTenant()
    {
        if (_dataSource is null) return;
        var store = new PostgresRunStore(_dataSource);
        var run = NewRun();
        await store.CreateAsync(run, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.UpdateStateAsync(run.Id, AgentRunState.Running, Ct));
        Assert.Equal(AgentRunState.Created, (await store.GetAsync(run.Id, "tenant-1", Ct))!.State);
        Assert.Null(await store.GetAsync(run.Id, "tenant-2", Ct));

        await store.UpdateStateAsync(run.Id, AgentRunState.Queued, Ct);
        await store.UpdateStateAsync(run.Id, AgentRunState.Running, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.UpdateStateAsync(run.Id, AgentRunState.Completed, Ct, expectedFrom: AgentRunState.Queued));
        await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, Now), Ct);
        await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, Now.AddHours(1)), Ct);
        Assert.Equal(Now, (await store.GetAsync(run.Id, "tenant-1", Ct))!.CompletedAt);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Failed, Now, "late"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.UpdateStateAsync(run.Id, AgentRunState.Running, Ct));
    }

    [Fact]
    public async Task Complete_ConcurrentWritersLetOnlyOneTerminalStateWin()
    {
        if (_dataSource is null) return;
        var store = new PostgresRunStore(_dataSource);
        var run = await RunningAsync(store);

        async Task<bool> Attempt(AgentRunState state)
        {
            try { await store.CompleteAsync(new RunCompletion(run.Id, state, Now), Ct); return true; }
            catch (InvalidOperationException) { return false; }
        }

        var results = await Task.WhenAll(Attempt(AgentRunState.Completed), Attempt(AgentRunState.Failed), Attempt(AgentRunState.Cancelled));
        Assert.Single(results, won => won);
        Assert.True(AgentRunTransitions.IsTerminal((await store.GetAsync(run.Id, "tenant-1", Ct))!.State));
    }

    [Fact]
    public async Task Heartbeat_ExecutionConfigAndCheckpointRoundTrip()
    {
        if (_dataSource is null) return;
        var store = new PostgresRunStore(_dataSource);
        var run = await RunningAsync(store);
        await store.RecordHeartbeatAsync(run.Id, Now.AddMinutes(3), Ct);
        await store.SetExecutionConfigurationAsync(run.Id, AgentRunExecutionMode.Auto, "client", "model", Ct);
        await store.SetToolCallCheckpointAsync(run.Id, new ToolCallCheckpoint([new("c1", "tool", "{}")], []), Ct);

        var loaded = (await store.GetAsync(run.Id, "tenant-1", Ct))!;
        Assert.Equal(Now.AddMinutes(3), loaded.LastHeartbeatAt);
        Assert.Equal("model", loaded.ResolvedModelId);
        Assert.Equal("c1", Assert.Single(loaded.ToolCallCheckpoint!.Calls).CallId);
        await store.SetToolCallCheckpointAsync(run.Id, null, Ct);
        Assert.Null((await store.GetAsync(run.Id, "tenant-1", Ct))!.ToolCallCheckpoint);
    }

    [Fact]
    public async Task ListStale_PagesByIdAndTreatsMissingHeartbeatAsCreationTime()
    {
        if (_dataSource is null) return;
        var store = new PostgresRunStore(_dataSource);
        var stale = new List<AgentRun>();
        for (var i = 0; i < 3; i++) stale.Add(await RunningAsync(store));
        var fresh = await RunningAsync(store);
        foreach (var run in stale) await store.RecordHeartbeatAsync(run.Id, Now.AddMinutes(-10), Ct);
        await store.RecordHeartbeatAsync(fresh.Id, Now, Ct);

        var cutoff = Now.AddMinutes(-5);
        var first = await store.ListStaleByStateAsync(AgentRunState.Running, cutoff, null, 2, Ct);
        Assert.Equal(2, first.Count);
        var second = await store.ListStaleByStateAsync(AgentRunState.Running, cutoff, first[^1].Id, 2, Ct);
        Assert.Single(second);
        Assert.Equal(stale.Select(r => r.Id).ToHashSet(), first.Concat(second).Select(r => r.Id).ToHashSet());
        Assert.DoesNotContain(fresh.Id, first.Concat(second).Select(r => r.Id));

        var noBeat = await RunningAsync(store);
        Assert.Contains(noBeat.Id, (await store.ListStaleByStateAsync(AgentRunState.Running, Now.AddMinutes(1), null, 50, Ct)).Select(r => r.Id));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await store.ListStaleByStateAsync(AgentRunState.Running, cutoff, null, 0, Ct));
    }

    [Fact]
    public async Task ToolApproval_IsCompareAndSetPerCallAndTenant()
    {
        if (_dataSource is null) return;
        var store = new PostgresRunStore(_dataSource);
        var run = await RunningAsync(store);
        await store.SetToolCallCheckpointAsync(run.Id, new ToolCallCheckpoint([], [], WaitingForApprovalCallId: "call-1"), Ct);
        await store.UpdateStateAsync(run.Id, AgentRunState.WaitingForApproval, Ct);

        Assert.False(await store.TryDecideToolCallAsync(run.Id, "tenant-2", "call-1", true, null, Ct));
        Assert.False(await store.TryDecideToolCallAsync(run.Id, "tenant-1", "other", true, null, Ct));
        var decisions = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(i => store.TryDecideToolCallAsync(run.Id, "tenant-1", "call-1", i % 2 == 0, "why", Ct).AsTask()));
        Assert.Single(decisions, d => d);
        var checkpoint = (await store.GetAsync(run.Id, "tenant-1", Ct))!.ToolCallCheckpoint!;
        Assert.NotNull(checkpoint.ApprovalGranted);
        Assert.Equal("why", checkpoint.ApprovalReason);
    }
}
