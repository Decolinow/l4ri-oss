using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class MemoryRecallNoSilentLossTests
{
    private static async Task<string?> RecallAsync(int tokenBudget, params MemorySearchResult[] results)
    {
        var memoryService = new Mock<IMemoryService>();
        memoryService
            .Setup(m => m.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(results.ToList());
        var rankingStore = new InMemoryMemoryRankingPolicyStore();
        await rankingStore.UpsertAsync(
            MemoryRankingPolicy.CreateDefault("tenant-a") with { AutoInjectIntoContext = true, AutoInjectTokenBudget = tokenBudget },
            cancellationToken: TestContext.Current.CancellationToken);
        var injector = new MemoryContextInjector(memoryService.Object, rankingPolicyStore: rankingStore);

        var result = await injector.BuildMemoryContextAsync(
            "tenant-a", "user-1", "query", sessionId: null, agentId: null,
            cancellationToken: TestContext.Current.CancellationToken);
        return result?.Text;
    }

    private static MemorySearchResult Memory(string id, string content)
        => new(id, content, 0.9, "s", "facts", 3, "r", DateTimeOffset.UtcNow);

    [Fact]
    public async Task ARecordThatDoesNotFitDoesNotHideTheSmallerOnesAfterIt()
    {
        var text = await RecallAsync(
            300,
            Memory("big", new string('b', 20_000)),
            Memory("small", "User prefers dark mode"));

        Assert.NotNull(text);
        Assert.Contains("User prefers dark mode", text, StringComparison.Ordinal);
        Assert.Contains("1 more recalled memory was not shown", text, StringComparison.Ordinal);
        Assert.EndsWith("</DURABLE_MEMORY_CONTEXT>", text.TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABestRecordLargerThanTheBudgetIsShortenedInsteadOfDroppingEverything()
    {
        var text = await RecallAsync(500, Memory("big", new string('b', 20_000)));

        Assert.NotNull(text);
        Assert.Contains("memoryId=\"big\"", text, StringComparison.Ordinal);
        Assert.Contains("shortened; call search_memory", text, StringComparison.Ordinal);
        Assert.True(text.Length <= 500 * 4);
    }

    [Fact]
    public void ALongMessageIsSearchedByItsBeginningAndItsEnd()
    {
        var input = "START" + new string('m', 10_000) + "THE QUESTION?";

        var query = MemoryContextInjector.BuildQuery(input, null, false);

        Assert.True(query.Length <= 4_000);
        Assert.StartsWith("START", query, StringComparison.Ordinal);
        Assert.EndsWith("THE QUESTION?", query, StringComparison.Ordinal);
    }
}
