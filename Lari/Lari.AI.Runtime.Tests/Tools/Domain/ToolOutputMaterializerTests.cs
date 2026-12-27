using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

public sealed class ToolOutputMaterializerTests : IDisposable
{
    private readonly string _workingDirectory = Path.Combine(
        Path.GetTempPath(),
        $"lari-tool-output-{Guid.NewGuid():N}");

    public ToolOutputMaterializerTests()
    {
        Directory.CreateDirectory(_workingDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workingDirectory))
        {
            Directory.Delete(_workingDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData("one\r\ntwo", 2)]
    [InlineData("one\r\ntwo\r\n", 2)]
    [InlineData("one\rtwo", 2)]
    [InlineData("one\n\nthree", 3)]
    public void CountLogicalLines_NormalizesNewlinesWithoutCountingTrailingEmptyLine(
        string value,
        int expected)
    {
        Assert.Equal(expected, ToolResponseLimits.CountLogicalLines(value));
    }

    [Fact]
    public async Task MaterializeAsync_ExactlyTwoHundredLinesStaysInline()
    {
        var materializer = new DefaultToolOutputMaterializer(_workingDirectory);
        var context = CreateContext("two-hundred");
        var output = string.Join("\n", Enumerable.Range(1, 200).Select(index => $"line {index}"));

        var result = await materializer.MaterializeAsync(context, output, 100_000, TestContext.Current.CancellationToken);

        Assert.Equal(output, result);
        Assert.False(Directory.Exists(Path.Combine(_workingDirectory, ".lari-temp")));
    }

    [Fact]
    public async Task SpillFileWrittenWithoutASession_IsReadableByReadFile()
    {
        var workspace = new LocalAgentWorkspaceDirectory(_workingDirectory);
        var materializer = new DefaultToolOutputMaterializer(_workingDirectory, workspaceDirectory: workspace);
        var fileTools = new FileSystemTools(_workingDirectory, workspace);
        var context = CreateContext("no-session") with { SessionId = string.Empty };
        var output = string.Join("\n", Enumerable.Range(1, 300).Select(index => $"line {index}"));

        var message = await materializer.MaterializeAsync(context, output, 100_000, TestContext.Current.CancellationToken);

        var path = System.Text.RegularExpressions.Regex.Match(message, "saved to '([^']+)'").Groups[1].Value;
        var read = await fileTools.ReadFileAsync(path, 1, 50, TestContext.Current.CancellationToken, context);
        Assert.Contains("line 1", read, StringComparison.Ordinal);
        Assert.DoesNotContain("Error", read, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaterializeAsync_WithAPerToolLineLimit_UsesIt()
    {
        var materializer = new DefaultToolOutputMaterializer(_workingDirectory);
        var output = string.Join("\n", Enumerable.Range(1, 500).Select(index => $"line {index}"));

        var result = await materializer.MaterializeAsync(
            CreateContext("per-tool-lines"), output, 100_000, maxInlineLines: 1000, TestContext.Current.CancellationToken);

        Assert.Equal(output, result);
    }

    [Fact]
    public async Task MaterializeAsync_WithASmallerPerToolLineLimit_SpillsEarlier()
    {
        var materializer = new DefaultToolOutputMaterializer(_workingDirectory);
        var output = string.Join("\n", Enumerable.Range(1, 50).Select(index => $"line {index}"));

        var result = await materializer.MaterializeAsync(
            CreateContext("per-tool-small"), output, 100_000, maxInlineLines: 10, TestContext.Current.CancellationToken);

        Assert.Contains("exceeded 10 lines", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaterializeAsync_TwoHundredAndOneLinesWritesCompleteOutputAndReturnsReadablePath()
    {
        var materializer = new DefaultToolOutputMaterializer(_workingDirectory);
        var fileTools = new FileSystemTools(_workingDirectory);
        var context = CreateContext("call_201");
        var output = string.Join("\n", Enumerable.Range(1, 201).Select(index => $"line {index}"));

        var result = await materializer.MaterializeAsync(context, output, 100, TestContext.Current.CancellationToken);

        Assert.Contains("exceeded 200 lines", result);
        Assert.DoesNotContain("line 1", result);

        var file = Assert.Single(Directory.GetFiles(
            Path.Combine(_workingDirectory, ".lari-temp"),
            "*.txt",
            SearchOption.AllDirectories));
        Assert.Equal(output, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));

        var relativePath = Path.GetRelativePath(_workingDirectory, file);
        var readResult = await fileTools.ReadFileAsync(relativePath, startLine: 200, endLine: 201, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("200 | line 200", readResult);
        Assert.Contains("201 | line 201", readResult);
    }

    [Fact]
    public async Task ReadFileAsync_OfASavedToolOutputThatIsGone_TellsTheModelToCallTheToolAgain()
    {
        var fileTools = new FileSystemTools(_workingDirectory);

        var savedOutput = await Assert.ThrowsAsync<ToolExecutionException>(() =>
            fileTools.ReadFileAsync(".lari-temp/tool-output/tenant/run/tool-1.txt", cancellationToken: TestContext.Current.CancellationToken));
        var ordinary = await Assert.ThrowsAsync<ToolExecutionException>(() =>
            fileTools.ReadFileAsync("notes/missing.txt", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ToolErrorCodes.NotFound, savedOutput.ErrorCode);
        Assert.Contains("expired", savedOutput.Message, StringComparison.Ordinal);
        Assert.Contains("Call the tool", savedOutput.Message, StringComparison.Ordinal);
        Assert.Contains("File not found", ordinary.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("expired", ordinary.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CleanupExpiredAsync_RemovesOnlyExpiredOutputs()
    {
        var materializer = new DefaultToolOutputMaterializer(
            _workingDirectory,
            retention: TimeSpan.FromHours(1));
        var oldContext = CreateContext("old");
        var currentContext = CreateContext("current");

        await materializer.MaterializeAsync(
            oldContext,
            string.Join("\n", Enumerable.Range(1, 201).Select(index => $"old {index}")),
            100_000,
            TestContext.Current.CancellationToken);
        await materializer.MaterializeAsync(
            currentContext,
            string.Join("\n", Enumerable.Range(1, 201).Select(index => $"current {index}")),
            100_000,
            TestContext.Current.CancellationToken);

        var files = Directory.GetFiles(
            Path.Combine(_workingDirectory, ".lari-temp"),
            "*.txt",
            SearchOption.AllDirectories);
        Assert.Equal(2, files.Length);
        var oldFile = files.Single(path => File.ReadAllText(path).StartsWith("old 1", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddHours(-2));

        var deleted = await materializer.CleanupExpiredAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, deleted);
        Assert.Single(Directory.GetFiles(
            Path.Combine(_workingDirectory, ".lari-temp"),
            "*.txt",
            SearchOption.AllDirectories));
    }

    [Fact]
    public async Task MaterializeAsync_WithSessionContext_StoresOutputInsideSessionWorkspace()
    {
        var workspace = new LocalAgentWorkspaceDirectory(_workingDirectory);
        var materializer = new DefaultToolOutputMaterializer(
            _workingDirectory,
            workspaceDirectory: workspace);
        var fileTools = new FileSystemTools(_workingDirectory, workspace);
        var context = CreateContext("session-call") with { SessionId = "session-a" };
        var output = string.Join("\n", Enumerable.Range(1, 201).Select(index => $"line {index}"));

        var result = await materializer.MaterializeAsync(
            context,
            output,
            100,
            TestContext.Current.CancellationToken);

        var sessionRoot = workspace.GetSessionDirectory("tenant-a", "user-a", "session-a");
        var file = Assert.Single(Directory.GetFiles(
            sessionRoot,
            "*.txt",
            SearchOption.AllDirectories));
        Assert.Contains(".lari-temp", file, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            Path.GetRelativePath(sessionRoot, file).Replace(Path.DirectorySeparatorChar, '/'),
            result,
            StringComparison.Ordinal);

        var readResult = await fileTools.ReadFileAsync(
            Path.GetRelativePath(sessionRoot, file),
            startLine: 201,
            endLine: 201,
            context: context,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("201 | line 201", readResult);
    }

    [Fact]
    public async Task CleanupExpiredAsync_WithWorkspaceRoot_RemovesStaleOutputInSessionWorkspace()
    {
        var workspace = new LocalAgentWorkspaceDirectory(_workingDirectory);
        var processDirectory = Path.Combine(_workingDirectory, "process-cwd");
        Directory.CreateDirectory(processDirectory);
        var materializer = new DefaultToolOutputMaterializer(
            processDirectory,
            retention: TimeSpan.FromHours(1),
            workspaceDirectory: workspace);
        var sessionRoot = workspace.GetSessionDirectory("tenant-a", "user-a", "session-stale");
        var staleDirectory = Path.Combine(sessionRoot, ".lari-temp", "tool-output", "tenant", "run");
        Directory.CreateDirectory(staleDirectory);
        var stale = Path.Combine(staleDirectory, "old-call.txt");
        await File.WriteAllTextAsync(stale, "stale", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));

        var deleted = await materializer.CleanupExpiredAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public async Task MaterializeAsync_SweepIsThrottledToOncePerInterval()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var materializer = new DefaultToolOutputMaterializer(
            _workingDirectory,
            retention: TimeSpan.FromHours(1),
            clock: clock,
            sweepInterval: TimeSpan.FromMinutes(10));
        var smallOutput = "small";

        // The first call performs the sweep.
        await materializer.MaterializeAsync(CreateContext("first"), smallOutput, 100, TestContext.Current.CancellationToken);

        var staleDirectory = Path.Combine(_workingDirectory, ".lari-temp", "tool-output", "tenant", "run");
        Directory.CreateDirectory(staleDirectory);
        var stale = Path.Combine(staleDirectory, "planted.txt");
        await File.WriteAllTextAsync(stale, "stale", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));

        // Inside the interval the scan is skipped, so the stale file survives.
        clock.Advance(TimeSpan.FromMinutes(1));
        await materializer.MaterializeAsync(CreateContext("second"), smallOutput, 100, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(stale));

        // Once the interval has elapsed the next call sweeps again.
        clock.Advance(TimeSpan.FromMinutes(10));
        await materializer.MaterializeAsync(CreateContext("third"), smallOutput, 100, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(stale));
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private static ToolInvocationContext CreateContext(string toolUseId)
        => new(
            toolUseId,
            "large_tool",
            "{}",
            AgentRunId.Create(),
            "tenant-a")
        {
            UserId = "user-a"
        };
}
