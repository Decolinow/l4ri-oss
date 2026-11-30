using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public class InMemoryStoreConcurrencyTests
{
    [Fact]
    public async Task InMemoryRunStore_HandlesConcurrentCreatesAndUpdatesWithoutCorruption()
    {
        var store = new InMemoryRunStore();
        const int runCount = 200;
        var runIds = Enumerable.Range(0, runCount)
            .Select(_ => new AgentRunId(Guid.NewGuid()))
            .ToArray();

        await Task.WhenAll(runIds.Select(async runId =>
        {
            await store.CreateAsync(new AgentRun(
                runId,
                new AgentId(Guid.NewGuid()),
                new AgentVersionId(Guid.NewGuid()),
                AgentRunState.Created,
                "input",
                "tenant-1",
                DateTimeOffset.UtcNow));
            await store.UpdateStateAsync(runId, AgentRunState.Queued);
            await store.UpdateStateAsync(runId, AgentRunState.Running);
            await store.CompleteAsync(new RunCompletion(
                runId,
                AgentRunState.Completed,
                DateTimeOffset.UtcNow));
        }));

        foreach (var runId in runIds)
        {
            var run = await store.GetAsync(runId, "tenant-1", cancellationToken: TestContext.Current.CancellationToken);
            Assert.NotNull(run);
            Assert.Equal(AgentRunState.Completed, run.State);
        }
    }

    [Fact]
    public async Task InMemoryToolRegistry_HandlesConcurrentRegistrationsWithoutCorruption()
    {
        var registry = new InMemoryToolRegistry();

        await Task.WhenAll(
            Task.Run(() => registry.RegisterAsync(new FileSystemTools(Path.GetTempPath())).AsTask(), cancellationToken: TestContext.Current.CancellationToken),
            Task.Run(() => registry.RegisterAsync(new SystemTools()).AsTask(), cancellationToken: TestContext.Current.CancellationToken),
            Task.Run(() => registry.RegisterAsync(new FileSystemTools(Path.GetTempPath())).AsTask(), cancellationToken: TestContext.Current.CancellationToken),
            Task.Run(() => registry.RegisterAsync(new SystemTools()).AsTask(), cancellationToken: TestContext.Current.CancellationToken));

        var descriptors = await registry.ListAsync(new ToolQuery(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(descriptors, d => d.Name == "read_file");
        Assert.Contains(descriptors, d => d.Name == "delete_file");
    }
}
