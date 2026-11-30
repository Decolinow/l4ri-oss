using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Skills;

public sealed class SkillActivationStoreTests
{
    [Fact]
    public async Task GetActivatedSkillKeysAsync_ReturnsEmptyForUnknownRun()
    {
        var store = new InMemorySkillActivationStore();

        var keys = await store.GetActivatedSkillKeysAsync(AgentRunId.Create(), TestContext.Current.CancellationToken);

        Assert.Empty(keys);
    }

    [Fact]
    public async Task ActivateAsync_RecordsSkillForThatRunOnly()
    {
        var store = new InMemorySkillActivationStore();
        var runA = AgentRunId.Create();
        var runB = AgentRunId.Create();

        await store.ActivateAsync(runA, "finance.reconcile", TestContext.Current.CancellationToken);

        var keysA = await store.GetActivatedSkillKeysAsync(runA, TestContext.Current.CancellationToken);
        var keysB = await store.GetActivatedSkillKeysAsync(runB, TestContext.Current.CancellationToken);

        Assert.Contains("finance.reconcile", keysA);
        Assert.Empty(keysB);
    }

    [Fact]
    public async Task ActivateAsync_IsIdempotentForTheSameSkill()
    {
        var store = new InMemorySkillActivationStore();
        var run = AgentRunId.Create();

        await store.ActivateAsync(run, "finance.reconcile", TestContext.Current.CancellationToken);
        await store.ActivateAsync(run, "finance.reconcile", TestContext.Current.CancellationToken);

        var keys = await store.GetActivatedSkillKeysAsync(run, TestContext.Current.CancellationToken);

        Assert.Single(keys);
    }

    [Fact]
    public async Task ActivateAsync_AccumulatesMultipleSkillsForTheSameRun()
    {
        var store = new InMemorySkillActivationStore();
        var run = AgentRunId.Create();

        await store.ActivateAsync(run, "finance.reconcile", TestContext.Current.CancellationToken);
        await store.ActivateAsync(run, "finance.forecast", TestContext.Current.CancellationToken);

        var keys = await store.GetActivatedSkillKeysAsync(run, TestContext.Current.CancellationToken);

        Assert.Equal(2, keys.Count);
        Assert.Contains("finance.reconcile", keys);
        Assert.Contains("finance.forecast", keys);
    }
}
