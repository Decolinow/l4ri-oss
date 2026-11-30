using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

public class FileSystemToolsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly FileSystemTools _tools;

    public FileSystemToolsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDir);
        _tools = new FileSystemTools(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    public async Task IoErrors_DoNotLeakTheAbsoluteWorkspacePath()
    {
        var ct = TestContext.Current.CancellationToken;
        await _tools.WriteFileAsync("blocker", "a file where a folder is needed", ct);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(
            async () => await _tools.WriteFileAsync("blocker/inner/file.txt", "x", ct));

        Assert.DoesNotContain(_tempDir, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.GetFileName(_tempDir), error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scrub_ReplacesTheRootWithRelativePaths()
    {
        var message = $"Could not find a part of the path '{Path.Combine(_tempDir, "a", "b.txt")}'. Root {_tempDir}.";

        var scrubbed = _tools.Scrub(message, context: null);

        Assert.DoesNotContain(_tempDir, scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Could not find a part of the path 'a", scrubbed);
        Assert.EndsWith("Root ..", scrubbed);
    }

    [Fact]
    public async Task Cancellation_IsNotTurnedIntoAnErrorResult()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await _tools.WriteFileAsync("never.txt", "x", cancelled.Token));
    }

    [Fact]
    public async Task ToolRegistry_PicksUpCorrectMetadata()
    {
        // Arrange
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(_tools, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var descriptors = await registry.ListAsync(new ToolQuery(), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        var deleteTool = descriptors.FirstOrDefault(t => t.Name == "delete_file");
        Assert.NotNull(deleteTool);
        Assert.Equal(ToolRisk.Destructive, deleteTool.Risk);
        Assert.True(deleteTool.RequiresApproval);

        var writeTool = descriptors.FirstOrDefault(t => t.Name == "write_file");
        Assert.NotNull(writeTool);
        Assert.Equal(ToolRisk.Write, writeTool.Risk);

        var readTool = descriptors.FirstOrDefault(t => t.Name == "read_file");
        Assert.NotNull(readTool);
        Assert.Equal(ToolRisk.ReadOnly, readTool.Risk);
        Assert.False(readTool.RequiresApproval);
    }

    [Fact]
    public async Task ReplaceText_DoesNotMatchAcrossIgnorableCharacters()
    {
        // A soft hyphen is ignored by culture-sensitive comparison, so the old IndexOf reported a match that the
        // ordinal Replace never made, and the tool still answered with "1 replacement".
        var ct = TestContext.Current.CancellationToken;
        await _tools.WriteFileAsync("soft.txt", "a­b", ct);

        var result = await _tools.ReplaceTextAsync("soft.txt", "ab", "x", ct).Text();

        Assert.StartsWith("Error", result, StringComparison.Ordinal);
        Assert.Equal("a­b", await File.ReadAllTextAsync(Path.Combine(_tempDir, "soft.txt"), ct));
    }

    [Fact]
    public async Task ReplaceText_RefusesAnEmptyOldText()
    {
        var ct = TestContext.Current.CancellationToken;
        await _tools.WriteFileAsync("empty.txt", "content", ct);

        var result = await _tools.ReplaceTextAsync("empty.txt", string.Empty, "x", ct).Text();

        Assert.StartsWith("Error", result, StringComparison.Ordinal);
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(_tempDir, "empty.txt"), ct));
    }

    [Fact]
    public async Task GrepSearch_DoesNotReadThroughASymbolicLinkToAFileOutsideTheWorkspace()
    {
        var ct = TestContext.Current.CancellationToken;
        var outsideDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(outsideDir);
        try
        {
            var outsideFile = Path.Combine(outsideDir, "secret.txt");
            await File.WriteAllTextAsync(outsideFile, "needle-outside-workspace", ct);
            await _tools.WriteFileAsync("inside.txt", "needle-inside-workspace", ct);
            try
            {
                File.CreateSymbolicLink(Path.Combine(_tempDir, "linked.txt"), outsideFile);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Assert.Skip($"Symbolic links cannot be created in this environment: {exception.Message}");
            }

            var result = await _tools.GrepSearchAsync("needle", cancellationToken: ct);

            Assert.Contains("needle-inside-workspace", result, StringComparison.Ordinal);
            Assert.DoesNotContain("needle-outside-workspace", result, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(outsideDir, true);
        }
    }

    [Fact]
    public async Task WriteAndRead_WorkCorrectly()
    {
        // Arrange
        string fileName = "test.txt";
        string content = "Hello World\nLine 2";

        // Act
        var writeResult = await _tools.WriteFileAsync(fileName, content, TestContext.Current.CancellationToken);
        var readResult = await _tools.ReadFileAsync(fileName, cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Contains("Successfully wrote", writeResult);
        Assert.Contains("Hello World", readResult);
        Assert.Contains("Line 2", readResult);
    }

    [Fact]
    public async Task ReadFile_WithRange_ReturnsOnlyRequestedLines()
    {
        // Arrange
        string fileName = "range.txt";
        string content = "Line 1\nLine 2\nLine 3\nLine 4\nLine 5";
        await _tools.WriteFileAsync(fileName, content, TestContext.Current.CancellationToken);

        // Act
        var result = await _tools.ReadFileAsync(fileName, startLine: 2, endLine: 3, cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Contains("2 | Line 2", result);
        Assert.Contains("3 | Line 3", result);
        Assert.DoesNotContain("1 | Line 1", result);
        Assert.DoesNotContain("4 | Line 4", result);
    }

    [Fact]
    public async Task ReadFile_PreservesIndentationAndAlignsMultiDigitLineNumbers()
    {
        var content = string.Join("\n", Enumerable.Range(1, 12).Select(index => index switch
        {
            9 => "\tindented",
            10 => "    spaces",
            11 => string.Empty,
            _ => $"Line {index}"
        }));
        await _tools.WriteFileAsync("formatted.txt", content, TestContext.Current.CancellationToken);

        var result = await _tools.ReadFileAsync("formatted.txt", startLine: 9, endLine: 11, cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Contains(" 9 | \tindented", result);
        Assert.Contains("10 |     spaces", result);
        Assert.Contains("11 | ", result);
        Assert.DoesNotContain("9: ", result);
    }

    [Fact]
    public async Task ReadFile_WhenRangeIsReversed_ReturnsActionableError()
    {
        await _tools.WriteFileAsync("range-error.txt", "one\ntwo\nthree", TestContext.Current.CancellationToken);

        var result = await _tools.ReadFileAsync("range-error.txt", startLine: 3, endLine: 2, cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Contains("endLine 2 is before startLine 3", result);
    }

    [Fact]
    public async Task FindInFile_ReturnsMatchesWithLineNumbersAndContext_WithoutReturningWholeFile()
    {
        var content = string.Join(
            "\n",
            Enumerable.Range(1, 5_000).Select(index =>
                index == 4_321 ? "IMPORTANT customer renewal" : $"noise line {index}"));
        await _tools.WriteFileAsync("large.txt", content, TestContext.Current.CancellationToken);

        var result = await _tools.FindInFileAsync(
            "large.txt",
            "customer renewal",
            contextLines: 1,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("4321 | IMPORTANT customer renewal", result);
        Assert.Contains("IMPORTANT customer renewal", result);
        Assert.Contains("5000 lines", result);
        Assert.DoesNotContain("noise line 1\n", result);
    }

    [Fact]
    public async Task GrepSearch_SupportsRecursiveGlobAndSearchesWithoutLoadingWholeFiles()
    {
        await _tools.WriteFileAsync("nested/deep/report.txt", "first\nneedle here", TestContext.Current.CancellationToken);
        await _tools.WriteFileAsync("nested/deep/other.md", "needle in markdown", TestContext.Current.CancellationToken);

        var result = await _tools.GrepSearchAsync(
            "needle",
            "nested/**/*.txt",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("nested", result);
        Assert.Contains("Line 2", result);
        Assert.Contains("needle here", result);
        Assert.DoesNotContain("markdown", result);
    }

    [Fact]
    public async Task WriteFile_ReturnsNormalizedPathAndDeterministicMetadata()
    {
        var result = await _tools.WriteFileAsync("nested/output.txt", "one\ntwo", TestContext.Current.CancellationToken);

        Assert.Contains("Successfully wrote 'nested/output.txt'", result);
        Assert.Contains("7 bytes", result);
        Assert.Contains("2 lines", result);
    }

    [Fact]
    public async Task GetValidatedPath_ReturnsErrorWhenOutsideWorkingDirectory()
    {
        // Act
        var result = await _tools.ReadFileAsync("../secret.txt", cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Contains("Error: Access denied", result);
    }

    [Fact]
    public async Task GetValidatedPath_RejectsAbsolutePathEscapingTheWorkingDirectory()
    {
        // Path.Combine(workingDir, absolutePath) discards workingDir entirely
        // and returns absolutePath unchanged — GetValidatedPath must still
        // catch this via the relative-path check, not rely on Combine to
        // have kept the path rooted at the sandbox.
        var outsideFile = Path.Combine(Path.GetTempPath(), $"lari_outside_{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(outsideFile, "TOP SECRET", cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            var result = await _tools.ReadFileAsync(outsideFile, cancellationToken: TestContext.Current.CancellationToken).Text();

            Assert.Contains("Error: Access denied", result);
        }
        finally
        {
            File.Delete(outsideFile);
        }
    }

    [Fact]
    public async Task GetValidatedPath_RejectsSiblingDirectoryWithMatchingStringPrefix()
    {
        // A prefix-only check (fullPath.StartsWith(workingDirectory)) would
        // wrongly allow this: "<tempDir>-evil" starts with the string
        // "<tempDir>" even though it is a completely different directory.
        var siblingDir = _tempDir + "-evil";
        try
        {
            Directory.CreateDirectory(siblingDir);
            var secretPath = Path.Combine(siblingDir, "secret.txt");
            await File.WriteAllTextAsync(secretPath, "TOP SECRET", cancellationToken: TestContext.Current.CancellationToken);

            var relativePath = Path.Combine(
                "..",
                Path.GetFileName(siblingDir),
                "secret.txt");
            var result = await _tools.ReadFileAsync(relativePath, cancellationToken: TestContext.Current.CancellationToken).Text();

            Assert.Contains("Error: Access denied", result);
        }
        finally
        {
            if (Directory.Exists(siblingDir))
            {
                Directory.Delete(siblingDir, true);
            }
        }
    }

    [Fact]
    public async Task SessionContext_IsolatedFromApplicationFilesAndParentDirectories()
    {
        var workspace = new LocalAgentWorkspaceDirectory(_tempDir);
        var tools = new FileSystemTools(_tempDir, workspace);
        var sessionRoot = workspace.GetSessionDirectory("tenant-a", "user-a", "session-a");
        await File.WriteAllTextAsync(
            Path.Combine(sessionRoot, "allowed.txt"),
            "workspace content",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(_tempDir, "appsettings.json"),
            "SECRET CONFIGURATION",
            TestContext.Current.CancellationToken);

        var context = new ToolInvocationContext(
            "tool-1",
            "read_file",
            "{}",
            AgentRunId.Create(),
            "tenant-a")
        {
            UserId = "user-a",
            SessionId = "session-a"
        };

        var allowed = await tools.ReadFileAsync(
            "allowed.txt",
            context: context,
            cancellationToken: TestContext.Current.CancellationToken).Text();
        var appSettings = await tools.ReadFileAsync(
            "appsettings.json",
            context: context,
            cancellationToken: TestContext.Current.CancellationToken).Text();
        var parent = await tools.ReadFileAsync(
            "../../appsettings.json",
            context: context,
            cancellationToken: TestContext.Current.CancellationToken).Text();

        Assert.Contains("workspace content", allowed);
        Assert.Contains("Error: File not found", appSettings);
        Assert.Contains("Error: Access denied", parent);
        Assert.DoesNotContain("SECRET CONFIGURATION", appSettings);
        Assert.DoesNotContain("SECRET CONFIGURATION", parent);
    }

    [Fact]
    public async Task ReplaceText_WorksExactlyOnce()
    {
        // Arrange
        string fileName = "replace.txt";
        string content = "The quick brown fox jumps over the lazy dog";
        await _tools.WriteFileAsync(fileName, content, TestContext.Current.CancellationToken);

        // Act
        var result = await _tools.ReplaceTextAsync(fileName, "quick brown", "fast red", TestContext.Current.CancellationToken).Text();
        var readResult = await _tools.ReadFileAsync(fileName, cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Contains("Successfully updated 'replace.txt' (1 replacement)", result);
        Assert.Contains("fast red", readResult);
        Assert.DoesNotContain("quick brown", readResult);
    }

    [Fact]
    public async Task ReplaceText_FailsIfMultipleMatches()
    {
        // Arrange
        string fileName = "multi.txt";
        string content = "apple apple apple";
        await _tools.WriteFileAsync(fileName, content, TestContext.Current.CancellationToken);

        // Act
        var result = await _tools.ReplaceTextAsync(fileName, "apple", "orange", TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Contains("Error: Multiple matches found", result);
    }

    [Fact]
    public async Task DeleteFile_Works()
    {
        // Arrange
        string fileName = "delete.txt";
        await _tools.WriteFileAsync(fileName, "content", TestContext.Current.CancellationToken);

        // Act
        var result = _tools.DeleteFile(fileName);
        var readResult = await _tools.ReadFileAsync(fileName, cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Contains("Successfully deleted", result);
        Assert.Contains("Error: File not found", readResult);
    }

    [Fact]
    public async Task Move_WorksForFiles()
    {
        // Arrange
        string source = "source.txt";
        string dest = "dest.txt";
        await _tools.WriteFileAsync(source, "content", TestContext.Current.CancellationToken);

        // Act
        var result = _tools.Move(source, dest);
        var readDest = await _tools.ReadFileAsync(dest, cancellationToken: TestContext.Current.CancellationToken).Text();
        var readSource = await _tools.ReadFileAsync(source, cancellationToken: TestContext.Current.CancellationToken).Text();

        // Assert
        Assert.Contains("Successfully moved file", result);
        Assert.Contains("content", readDest);
        Assert.Contains("Error: File not found", readSource);
    }

    [Fact]
    public async Task ReadFile_DefaultRange_FitsTheInlineLimit()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lari-readfile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllLinesAsync(
                Path.Combine(directory, "long.txt"),
                Enumerable.Range(1, 1000).Select(i => $"line {i}"),
                TestContext.Current.CancellationToken);
            var tools = new FileSystemTools(directory);

            var result = await tools.ReadFileAsync("long.txt", cancellationToken: TestContext.Current.CancellationToken).Text();

            Assert.True(ToolResponseLimits.CountLogicalLines(result) <= ToolResponseLimits.DefaultMaxLines);
            var lastLine = result.TrimEnd().Split('\n')[^1];
            Assert.Contains("file has 1000 lines", lastLine, StringComparison.Ordinal);
            Assert.Contains("startLine", lastLine, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
