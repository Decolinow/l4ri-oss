using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Moq;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

/// <summary>A tool result is never cut without the caller being told, and what did not fit stays reachable.</summary>
public sealed class ToolResultCompletenessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lari-complete-{Guid.NewGuid():N}");

    public ToolResultCompletenessTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static ToolInvocationContext Context(string tool = "t") => new("call-1", tool, "{}", AgentRunId.Create(), "tenant-a")
    {
        UserId = "user-1",
        SessionId = "session-1"
    };

    [Fact]
    public async Task ReadFile_ReturnsALineOfThreeThousandCharactersWhole()
    {
        var line = new string('x', 3_000);
        await File.WriteAllTextAsync(Path.Combine(_root, "long.txt"), line, TestContext.Current.CancellationToken);
        var tools = new FileSystemTools(_root);

        var read = await tools.ReadFileAsync("long.txt", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(line, read, StringComparison.Ordinal);
        Assert.DoesNotContain("line cut", read, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadFile_TheLineLimitIsConfigurable_AndACutSaysTheLimit()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "long.txt"), new string('y', 500), TestContext.Current.CancellationToken);
        var tools = new FileSystemTools(_root, options: new FileSystemToolOptions { MaxLineCharacters = 100 });

        var read = await tools.ReadFileAsync("long.txt", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("[line cut: 500 characters, limit 100]", read, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Materialize_OverTheCharacterLimitWithOneLine_SavesTheWholeResultAndSaysWhere()
    {
        var materializer = new DefaultToolOutputMaterializer(_root);
        var output = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 3_000).Select(i => $"\"item-{i:D5}\"")) + "]}";

        var result = await materializer.MaterializeAsync(Context(), output, 16_000, TestContext.Current.CancellationToken);

        Assert.StartsWith(output[..16_000], result, StringComparison.Ordinal);
        var path = System.Text.RegularExpressions.Regex.Match(result, "saved to '([^']+)'").Groups[1].Value;
        Assert.NotEmpty(path);
        Assert.Contains("read_file", result, StringComparison.Ordinal);
        var saved = await File.ReadAllTextAsync(Path.Combine(_root, path), TestContext.Current.CancellationToken);
        Assert.Equal(output.Length, saved.Replace("\n", "").Length);
    }

    [Fact]
    public async Task Materialize_TheSavedFileOfAHugeLine_IsFullyReadableWithReadFile()
    {
        var materializer = new DefaultToolOutputMaterializer(_root);
        var output = string.Join(" ", Enumerable.Range(0, 6_000).Select(i => $"w{i:D5}"));
        var result = await materializer.MaterializeAsync(Context(), output, 1_000, TestContext.Current.CancellationToken);
        var path = System.Text.RegularExpressions.Regex.Match(result, "saved to '([^']+)'").Groups[1].Value;
        var tools = new FileSystemTools(_root);

        var read = await tools.ReadFileAsync(path, 1, 100, TestContext.Current.CancellationToken);

        Assert.Contains("w05999", read, StringComparison.Ordinal);
        Assert.DoesNotContain("line cut", read, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Materialize_ASmallResultStaysInline()
    {
        var materializer = new DefaultToolOutputMaterializer(_root);
        var result = await materializer.MaterializeAsync(Context(), "short", 16_000, TestContext.Current.CancellationToken);
        Assert.Equal("short", result);
        Assert.False(Directory.Exists(Path.Combine(_root, ".lari-temp")));
    }

    private static MemorySearchResult Memory(int index)
        => new($"m{index}", new string('c', 3_000) + index, 0.9, "s", "general", 3, "r", DateTimeOffset.UtcNow);

    [Fact]
    public async Task SearchMemory_ReturnsWholeMemoriesSaysHowManyAreShownAndPagesWithOffset()
    {
        var service = new Mock<IMemoryService>();
        service
            .Setup(s => s.SearchAsync("tenant-a", "user-1", "q", null, 20, It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 12).Select(Memory).ToList());
        var tools = new MemoryTools(service.Object);

        var first = JsonDocument.Parse(await tools.SearchMemory(Context("search_memory"), "q", limit: 20, cancellationToken: TestContext.Current.CancellationToken)).RootElement;

        var shown = first.GetProperty("shown").GetInt32();
        Assert.Equal(12, first.GetProperty("total").GetInt32());
        Assert.True(shown is > 0 and < 12);
        Assert.True(first.GetProperty("hasMore").GetBoolean());
        Assert.Equal(shown, first.GetProperty("nextOffset").GetInt32());
        Assert.Equal(shown, first.GetProperty("memories").GetArrayLength());

        var next = JsonDocument.Parse(await tools.SearchMemory(Context("search_memory"), "q", limit: 20, cancellationToken: TestContext.Current.CancellationToken, offset: shown)).RootElement;
        Assert.Equal("m" + shown, next.GetProperty("memories")[0].GetProperty("memoryId").GetString());
    }
}
