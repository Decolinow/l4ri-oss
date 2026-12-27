using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.BuiltIn;
using Moq;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>The memory tool results are read by a model: accented text stays as written and is not turned into \\u00XX escapes.</summary>
public sealed class MemoryToolsEncodingTests
{
    private const string Accented = "Prefere café sem açúcar, à tarde; não gosta de pão — “ok”";

    private static ToolInvocationContext Context(string tool) => new("call-1", tool, "{}", AgentRunId.Create(), "tenant-a")
    {
        UserId = "user-1",
        SessionId = "session-1"
    };

    [Fact]
    public async Task SearchMemory_KeepsAccentsLegible_AndTheJsonRoundTrips()
    {
        var service = new Mock<IMemoryService>();
        service
            .Setup(s => s.SearchAsync("tenant-a", "user-1", "café", null, 5, It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MemorySearchResult("memória-1", Accented + " </tag>", 0.8, "sessão-1", "preferência", 3, "razão", DateTimeOffset.UtcNow)]);
        var tools = new MemoryTools(service.Object);

        var json = await tools.SearchMemory(Context("search_memory"), "café", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("café sem açúcar", json);
        Assert.Contains("preferência", json);
        Assert.DoesNotContain("\\u00", json.Replace("\\u003C", "").Replace("\\u003E", ""), StringComparison.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(json);
        var memory = document.RootElement.GetProperty("memories")[0];
        Assert.Equal(Accented + " </tag>", memory.GetProperty("Content").GetString());
        Assert.Equal("memória-1", memory.GetProperty("memoryId").GetString());
    }

    [Fact]
    public async Task SaveMemory_KeepsAccentsLegible()
    {
        var service = new Mock<IMemoryService>();
        service
            .Setup(s => s.SaveAsync("tenant-a", "user-1", It.IsAny<SaveMemoryCommand>(), It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserMemory("memória-1", Accented, "tenant-a", "user-1", "session-1", Guid.NewGuid().ToString(), "preferência", 4, "razão", DateTimeOffset.UtcNow));
        var tools = new MemoryTools(service.Object);

        var json = await tools.SaveMemory(Context("save_memory"), Accented, "razão", "preferência", 4, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("memória-1", json);
        Assert.Contains("preferência", json);
        Assert.DoesNotContain("\\u00", json, StringComparison.OrdinalIgnoreCase);
        Assert.True(JsonDocument.Parse(json).RootElement.GetProperty("saved").GetBoolean());
    }

    [Fact]
    public async Task DeleteMemory_DeletesOnlyThroughTheOwnerOfTheContext()
    {
        var service = new Mock<IMemoryService>();
        service.Setup(s => s.DeleteAsync("tenant-a", "user-1", "memory-1", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        service.Setup(s => s.DeleteAsync("tenant-a", "user-1", "someone-elses", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var tools = new MemoryTools(service.Object);

        var forgotten = JsonDocument.Parse(await tools.DeleteMemory(Context("delete_memory"), " memory-1 ", TestContext.Current.CancellationToken));
        var foreign = JsonDocument.Parse(await tools.DeleteMemory(Context("delete_memory"), "someone-elses", TestContext.Current.CancellationToken));

        Assert.True(forgotten.RootElement.GetProperty("deleted").GetBoolean());
        Assert.False(foreign.RootElement.GetProperty("deleted").GetBoolean());
        service.Verify(s => s.DeleteAsync("tenant-a", "user-1", "memory-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void DeleteMemory_IsAWriteRiskTool()
    {
        var attribute = typeof(MemoryTools).GetMethod(nameof(MemoryTools.DeleteMemory))!
            .GetCustomAttributes(typeof(LariToolAttribute), false).Cast<LariToolAttribute>().Single();

        Assert.Equal("delete_memory", attribute.Name);
        Assert.Equal(ToolRisk.Write, attribute.Risk);
        Assert.True(attribute.RequiresApproval);
    }
}
