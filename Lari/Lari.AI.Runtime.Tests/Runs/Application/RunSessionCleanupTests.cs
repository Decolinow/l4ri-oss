using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class RunSessionCleanupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<AgentRunId> CreateRunAsync(InMemoryRunStore runs, string session, AgentRunId? parent = null)
    {
        var run = new AgentRun(
            AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Created, "input", "t", DateTimeOffset.UtcNow)
        {
            SessionId = session,
            ParentRunId = parent
        };
        await runs.CreateAsync(run, Ct);
        return run.Id;
    }

    [Fact]
    public async Task DeletingASessionRemovesStepsCheckpointsArtifactsEventsAndRunsOfThatSessionOnly()
    {
        var runs = new InMemoryRunStore();
        var events = new InMemoryAgentRunEventStore();
        var steps = new InMemoryRunStepIdempotencyStore();
        var checkpoints = new InMemoryRunCheckpointStore();
        var artifacts = new InMemoryRunArtifactStore();
        var mine = await CreateRunAsync(runs, "s1");
        var child = await CreateRunAsync(runs, "other", mine);
        var other = await CreateRunAsync(runs, "s2");
        foreach (var id in new[] { mine, child, other })
        {
            await steps.TryBeginAsync(id, "tool", "k", Ct);
            await steps.CompleteAsync(id, "tool", "k", "secret result", false, Ct);
            await checkpoints.UpsertAsync(new AgentRunCheckpoint(id, AgentRunState.Running, 1, DateTimeOffset.UtcNow), Ct);
            await artifacts.AddRangeAsync([new RunArtifactRecord("t", id, "f1", "a.txt", "a.txt", 1, "00", "u", null, DateTimeOffset.UtcNow)], Ct);
        }

        var cleanup = new RunSessionCleanup(runs, events, steps, checkpoints, artifacts);
        await cleanup.DeleteSessionAsync("t", "s1", Ct);

        foreach (var gone in new[] { mine, child })
        {
            Assert.Null(await runs.GetAsync(gone, "t", Ct));
            Assert.Null(await steps.GetAsync(gone, "tool", "k", Ct));
            Assert.Null(await checkpoints.GetAsync(gone, Ct));
            Assert.Empty(await artifacts.ListByRunAsync("t", gone, Ct));
        }

        Assert.NotNull(await runs.GetAsync(other, "t", Ct));
        Assert.NotNull(await steps.GetAsync(other, "tool", "k", Ct));
        Assert.NotNull(await checkpoints.GetAsync(other, Ct));
        Assert.Single(await artifacts.ListByRunAsync("t", other, Ct));
    }

    [Fact]
    public async Task AStoreThatIsNotRegisteredIsSkipped()
    {
        var runs = new InMemoryRunStore();
        var id = await CreateRunAsync(runs, "s1");

        await new RunSessionCleanup(runs).DeleteSessionAsync("t", "s1", Ct);

        Assert.Null(await runs.GetAsync(id, "t", Ct));
    }
}
