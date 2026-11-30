using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Moq;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// <see cref="MemoryTools"/> mocks <see cref="IMemoryService"/> directly, so
/// this file is unaffected by the split of the concrete implementation into
/// <c>CompositeMemoryService</c> + <c>IMemoryBackend</c> tiers — see
/// <c>VectorMemoryBackendTests</c>, <c>InMemoryFullTextMemoryBackendTests</c>,
/// <c>CompositeMemoryServiceTests</c>, and <c>MemoryGovernanceTests</c> for
/// that coverage.
/// </summary>
public sealed class MemoryTests
{
    [Fact]
    public async Task SaveMemory_CalledTwiceWithTheSameToolCall_StoresOneMemory()
    {
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()]);
        var tools = new MemoryTools(service);
        var runId = new AgentRunId(Guid.Parse("019fa153-33ce-7f3e-8990-ee92c4f17c1f"));
        ToolInvocationContext Context(string toolUseId) => new(toolUseId, "save_memory", "{}", runId, "tenant-a")
        {
            UserId = "user-1",
            SessionId = "session-1"
        };

        var first = await tools.SaveMemory(Context("call-1"), "Prefers concise answers.", "Improves answers", "preference", 4, cancellationToken: TestContext.Current.CancellationToken);
        var retry = await tools.SaveMemory(Context("call-1"), "Prefers concise answers.", "Improves answers", "preference", 4, cancellationToken: TestContext.Current.CancellationToken);
        var other = await tools.SaveMemory(Context("call-2"), "Likes tea in the morning.", "Improves answers", "preference", 4, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            JsonDocument.Parse(first).RootElement.GetProperty("memoryId").GetString(),
            JsonDocument.Parse(retry).RootElement.GetProperty("memoryId").GetString());
        Assert.NotEqual(
            JsonDocument.Parse(first).RootElement.GetProperty("memoryId").GetString(),
            JsonDocument.Parse(other).RootElement.GetProperty("memoryId").GetString());
        var found = await service.SearchAsync("tenant-a", "user-1", "concise", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(found);
    }

    [Fact]
    public async Task MemoryTools_UseAuthenticatedUserAndCurrentSessionContext()
    {
        var service = new Mock<IMemoryService>();
        SaveMemoryCommand? capturedCommand = null;
        service
            .Setup(memory => memory.SaveAsync(
                "tenant-a",
                "user-1",
                It.IsAny<SaveMemoryCommand>(),
                It.IsAny<AgentId?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, SaveMemoryCommand, AgentId?, CancellationToken>(
                (_, _, command, _, _) => capturedCommand = command)
            .ReturnsAsync(new UserMemory(
                "memory-1",
                "Prefers concise answers.",
                "tenant-a",
                "user-1",
                "session-1",
                "019fa153-33ce-7f3e-8990-ee92c4f17c1f",
                "preference",
                4,
                "Improves future answers",
                DateTimeOffset.UtcNow));
        var tools = new MemoryTools(service.Object);
        var context = new ToolInvocationContext(
            "call-1",
            "save_memory",
            "{}",
            new AgentRunId(Guid.Parse("019fa153-33ce-7f3e-8990-ee92c4f17c1f")),
            "tenant-a")
        {
            UserId = "user-1",
            SessionId = "session-1"
        };

        var response = await tools.SaveMemory(
            context,
            "Prefers concise answers.",
            "Improves future answers",
            "preference",
            4,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("session-1", capturedCommand!.SessionId);
        Assert.Equal(context.RunId.Value.ToString(), capturedCommand.RunId);
        Assert.True(JsonDocument.Parse(response).RootElement.GetProperty("saved").GetBoolean());
    }

    [Fact]
    public async Task MemoryTools_SaveMemory_ResolvesAgentIdFromRunStore()
    {
        var expectedAgentId = AgentId.Create();
        var runId = new AgentRunId(Guid.Parse("019fa153-33ce-7f3e-8990-ee92c4f17c1f"));
        var service = new Mock<IMemoryService>();
        AgentId? capturedAgentId = null;
        service
            .Setup(memory => memory.SaveAsync(
                "tenant-a",
                "user-1",
                It.IsAny<SaveMemoryCommand>(),
                It.IsAny<AgentId?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, SaveMemoryCommand, AgentId?, CancellationToken>(
                (_, _, _, agentId, _) => capturedAgentId = agentId)
            .ReturnsAsync(new UserMemory(
                "memory-1",
                "Prefers concise answers.",
                "tenant-a",
                "user-1",
                "session-1",
                runId.Value.ToString(),
                "preference",
                4,
                "Improves future answers",
                DateTimeOffset.UtcNow));

        var runStore = new Mock<IRunStore>();
        runStore
            .Setup(store => store.GetAsync(runId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRun(
                runId,
                expectedAgentId,
                AgentVersionId.Create(),
                AgentRunState.Running,
                "input",
                "tenant-a",
                DateTimeOffset.UtcNow));

        var tools = new MemoryTools(service.Object, runStore.Object);
        var context = new ToolInvocationContext(
            "call-1",
            "save_memory",
            "{}",
            runId,
            "tenant-a")
        {
            UserId = "user-1",
            SessionId = "session-1"
        };

        _ = await tools.SaveMemory(
            context,
            "Prefers concise answers.",
            "Improves future answers",
            "preference",
            4,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expectedAgentId, capturedAgentId);
    }

    [Fact]
    public async Task MemoryTools_SearchMemory_SurfacesEffectiveConfig()
    {
        var service = new Mock<IMemoryService>();
        service
            .Setup(memory => memory.SearchAsync(
                "tenant-a",
                "user-1",
                "preferences",
                It.IsAny<string?>(),
                It.IsAny<int>(),
                It.IsAny<AgentId?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new MemorySearchResult(
                    "memory-1",
                    "Prefers concise answers.",
                    0.9,
                    "session-1",
                    "preference",
                    4,
                    "reason",
                    DateTimeOffset.UtcNow)
            ]);
        var resolver = new StubMemoryConfigResolver
        {
            Config = new MemoryConfig
            {
                ActiveTiers = [MemoryTierKind.FullText, MemoryTierKind.Vector],
                FinalTopK = 7,
                AutoInjectIntoContext = true
            }
        };
        var tools = new MemoryTools(service.Object, configResolver: resolver);
        var context = new ToolInvocationContext(
            "call-1",
            "search_memory",
            "{}",
            AgentRunId.Create(),
            "tenant-a")
        {
            UserId = "user-1"
        };

        var response = await tools.SearchMemory(
            context,
            "preferences",
            cancellationToken: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(response);
        var config = json.RootElement.GetProperty("config");
        Assert.Equal(
            new[] { "FullText", "Vector" },
            config.GetProperty("activeTiers")
                .EnumerateArray()
                .Select(tier => tier.GetString())
                .ToArray());
        Assert.Equal(7, config.GetProperty("finalTopK").GetInt32());
        Assert.True(config.GetProperty("autoInjectIntoContext").GetBoolean());
    }
}
