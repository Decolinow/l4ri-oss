using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class RunHistoryRetentionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SweepAsync_RemovesOldFinishedRunsAndOldEvents_AndKeepsRecentAndActiveOnes()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var runs = new InMemoryRunStore();
        var events = new InMemoryAgentRunEventStore();
        var old = Now.AddDays(-400);
        var finishedOld = await CreateAsync(runs, old, finish: true, cancellation);
        var activeOld = await CreateAsync(runs, old, finish: false, cancellation);
        var finishedRecent = await CreateAsync(runs, Now.AddDays(-10), finish: true, cancellation);
        await events.AppendAsync(Event(finishedOld, old), cancellation);
        await events.AppendAsync(Event(finishedRecent, Now.AddDays(-10)), cancellation);
        var service = new RunHistoryRetentionService(runs, events, new RunHistoryRetentionOptions { BatchSize = 1 }, timeProvider: new FixedTime(Now));

        var (removedRuns, removedEvents) = await service.SweepAsync(cancellation);

        Assert.Equal(1, removedRuns);
        Assert.Equal(1, removedEvents);
        Assert.Null(await runs.GetAsync(finishedOld, "t", cancellation));
        Assert.NotNull(await runs.GetAsync(activeOld, "t", cancellation));
        Assert.NotNull(await runs.GetAsync(finishedRecent, "t", cancellation));
        Assert.Empty(await events.GetByRunAsync(finishedOld, cancellationToken: cancellation));
        Assert.Single(await events.GetByRunAsync(finishedRecent, cancellationToken: cancellation));
    }

    [Fact]
    public void TheOptionsDefaultToOnWith180DaysAndReadTheConfiguration()
    {
        var defaults = new RunHistoryRetentionOptions();
        Assert.True(defaults.Enabled);
        Assert.Equal(TimeSpan.FromDays(180), defaults.Retention);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runs:Retention:Enabled"] = "false",
            ["Runs:Retention:RetentionDays"] = "30",
            ["Runs:Retention:BatchSize"] = "50"
        }).Build();
        var read = RunHistoryRetentionOptions.FromConfiguration(configuration);

        Assert.False(read.Enabled);
        Assert.Equal(TimeSpan.FromDays(30), read.Retention);
        Assert.Equal(50, read.BatchSize);
    }

    [Fact]
    public void TheOptionsRejectANonPositiveRetention()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runs:Retention:RetentionDays"] = "0"
        }).Build();

        Assert.Throws<InvalidOperationException>(() => RunHistoryRetentionOptions.FromConfiguration(configuration));
    }

    [Theory]
    [InlineData("Runs:Retention:RetentionDays", "")]
    [InlineData("Runs:Retention:RetentionDays", "90d")]
    [InlineData("Runs:Retention:RetentionDays", "0.5")]
    [InlineData("Runs:Retention:Tenants:acme:RetentionDays", "0.001")]
    [InlineData("Runs:Retention:RetentionDay", "900")]
    [InlineData("Runs:Retention:Tenants:acme:RetentionDay", "900")]
    [InlineData("Runs:Retention:Tenants:acme:RetentionDays", "-1")]
    public void TheOptionsRejectWhatTheyCannotRead(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

        Assert.Throws<InvalidOperationException>(() => RunHistoryRetentionOptions.FromConfiguration(configuration));
    }

    [Fact]
    public async Task SweepAsync_AppliesEachTenantsOwnRetention()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var store = new InMemoryChatStore();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runs:Retention:Tenants:short:RetentionDays"] = "30",
            ["Runs:Retention:Tenants:forever:Enabled"] = "false",
            ["Runs:Retention:Tenants:plain:Enabled"] = "true"
        }).Build();
        var shortOld = await SessionAsync(store, "short", Now.AddDays(-60), null, cancellation);
        var foreverOld = await SessionAsync(store, "forever", Now.AddDays(-900), null, cancellation);
        var plainRecent = await SessionAsync(store, "plain", Now.AddDays(-60), null, cancellation);
        var plainActive = await SessionAsync(store, "plain", Now.AddDays(-900), Now.AddDays(-1), cancellation);
        var plainIdle = await SessionAsync(store, "plain", Now.AddDays(-900), Now.AddDays(-200), cancellation);
        var plainPinned = await SessionAsync(store, "plain", Now.AddDays(-900), null, cancellation, pinned: true);
        var service = new RunHistoryRetentionService(
            new InMemoryRunStore(), new InMemoryAgentRunEventStore(), RunHistoryRetentionOptions.FromConfiguration(configuration),
            timeProvider: new FixedTime(Now), conversations: new ConversationRetention(store, store));

        await service.SweepAsync(cancellation);

        Assert.Null(await store.GetAsync(shortOld, "short", cancellation));
        Assert.Null(await store.GetAsync(plainIdle, "plain", cancellation));
        Assert.NotNull(await store.GetAsync(foreverOld, "forever", cancellation));
        Assert.NotNull(await store.GetAsync(plainRecent, "plain", cancellation));
        Assert.NotNull(await store.GetAsync(plainActive, "plain", cancellation));
        Assert.NotNull(await store.GetAsync(plainPinned, "plain", cancellation));
    }

    [Theory]
    [InlineData(-400, false, false)]
    [InlineData(-400, true, true)]
    [InlineData(-10, true, false)]
    public async Task SweepTenantAsync_KeepsAnIdleConversationWithAnActiveOrRecentRun(int runDay, bool finish, bool removed)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var store = new InMemoryChatStore();
        var runs = new InMemoryRunStore();
        var session = await SessionAsync(store, "t", Now.AddDays(-900), Now.AddDays(-400), cancellation);
        await CreateAsync(runs, Now.AddDays(runDay), finish, cancellation, session.ToString());
        var retention = new ConversationRetention(store, store, runStore: runs);

        var count = await retention.SweepTenantAsync("t", Now.AddDays(-180), 10, cancellation);

        Assert.Equal(removed ? 1 : 0, count);
        Assert.Equal(removed, await store.GetAsync(session, "t", cancellation) is null);
    }

    [Theory]
    [InlineData("acmee", "900", false)]
    [InlineData("acmee", null, false)]
    [InlineData("acmee", "30", true)]
    [InlineData("ACME", "900", true)]
    public async Task SweepAsync_RemovesNothing_WhileALongerOverrideNamesAnUnknownTenant(string id, string? days, bool removesPlain)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var store = new InMemoryChatStore();
        var tenants = new InMemoryTenantStore();
        await tenants.CreateAsync(new Tenant("acme", "Acme", TenantStatus.Active, false, Now, Now), cancellation);
        await tenants.CreateAsync(new Tenant("plain", "Plain", TenantStatus.Active, false, Now, Now), cancellation);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Runs:Retention:Tenants:{id}:{(days is null ? "Enabled" : "RetentionDays")}"] = days ?? "false"
        }).Build();
        var acmeOld = await SessionAsync(store, "acme", Now.AddDays(-100), null, cancellation);
        var plainOld = await SessionAsync(store, "plain", Now.AddDays(-400), null, cancellation);
        var service = new RunHistoryRetentionService(
            new InMemoryRunStore(), new InMemoryAgentRunEventStore(), RunHistoryRetentionOptions.FromConfiguration(configuration),
            timeProvider: new FixedTime(Now), conversations: new ConversationRetention(store, store), tenants: tenants);

        await service.SweepAsync(cancellation);

        Assert.NotNull(await store.GetAsync(acmeOld, "acme", cancellation));
        Assert.Equal(removesPlain, await store.GetAsync(plainOld, "plain", cancellation) is null);
    }

    [Fact]
    public async Task SweepAsync_RemovesTheStepsAndCheckpointsOfTheRunsItRemoves_AndKeepsThoseOfTheOthers()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var runs = new InMemoryRunStore();
        var steps = new InMemoryRunStepIdempotencyStore();
        var checkpoints = new InMemoryRunCheckpointStore();
        var old = await CreateAsync(runs, Now.AddDays(-400), finish: true, cancellation);
        var active = await CreateAsync(runs, Now.AddDays(-400), finish: false, cancellation);
        var recent = await CreateAsync(runs, Now.AddDays(-10), finish: true, cancellation);
        foreach (var runId in new[] { old, active, recent })
        {
            await steps.TryBeginAsync(runId, "tool", "call-1", cancellation);
            await checkpoints.UpsertAsync(new AgentRunCheckpoint(runId, AgentRunState.Running, 1, Now) { TenantId = "t" }, cancellation);
        }

        var service = new RunHistoryRetentionService(
            runs, new InMemoryAgentRunEventStore(), new RunHistoryRetentionOptions { BatchSize = 1 }, timeProvider: new FixedTime(Now),
            records: new RunSessionCleanup(runs, steps: steps, checkpoints: checkpoints));

        var (removed, _) = await service.SweepAsync(cancellation);

        Assert.Equal(1, removed);
        Assert.Null(await steps.GetAsync(old, "tool", "call-1", cancellation));
        Assert.Null(await checkpoints.GetAsync(old, cancellation));
        Assert.NotNull(await steps.GetAsync(active, "tool", "call-1", cancellation));
        Assert.NotNull(await checkpoints.GetAsync(active, cancellation));
        Assert.NotNull(await steps.GetAsync(recent, "tool", "call-1", cancellation));
        Assert.NotNull(await checkpoints.GetAsync(recent, cancellation));
    }

    private static async Task<Guid> SessionAsync(
        InMemoryChatStore store, string tenant, DateTimeOffset createdAt, DateTimeOffset? messageAt, CancellationToken cancellation, bool pinned = false)
    {
        var session = new ChatSession(Guid.NewGuid(), tenant, createdAt) { PinnedAt = pinned ? createdAt : null };
        await store.UpsertAsync(session, cancellation);
        if (messageAt is { } at)
        {
            await store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), session.Id, ChatRole.User, at) { TenantId = tenant, Content = "hi" }, cancellation);
        }

        return session.Id;
    }

    private static async Task<AgentRunId> CreateAsync(
        InMemoryRunStore runs, DateTimeOffset createdAt, bool finish, CancellationToken cancellation, string? sessionId = null)
    {
        var run = new AgentRun(
            AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Created, "input", "t", createdAt)
        {
            SessionId = sessionId
        };
        await runs.CreateAsync(run, cancellation);
        if (finish)
        {
            await runs.UpdateStateAsync(run.Id, AgentRunState.Queued, cancellation);
            await runs.UpdateStateAsync(run.Id, AgentRunState.Running, cancellation);
            await runs.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Completed, createdAt.AddMinutes(1)), cancellation);
        }

        return run.Id;
    }

    private static AgentRunEvent Event(AgentRunId runId, DateTimeOffset at)
        => new(AgentRunEventType.OutputDeltaProduced, "text", at) { RunId = runId, TenantId = "t", Sequence = 1 };

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
