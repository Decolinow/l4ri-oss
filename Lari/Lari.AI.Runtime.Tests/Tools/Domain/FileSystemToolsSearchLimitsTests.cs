using System.Text;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

public sealed class FileSystemToolsSearchLimitsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private readonly FileSystemTools _tools;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public FileSystemToolsSearchLimitsTests()
    {
        Directory.CreateDirectory(_root);
        _tools = new FileSystemTools(_root);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public async Task Grep_WithMoreMatchesThanTheLimit_SaysItShowsTheFirstOnes_AndSkipsALockedFile()
    {
        Write("a.txt", string.Join('\n', Enumerable.Range(0, 150).Select(i => $"needle {i}")));

        var result = await _tools.GrepSearchAsync("needle", cancellationToken: Ct);

        Assert.Equal(100, result.Split('\n').Count(line => line.Contains("needle ")));
        Assert.Contains("showing the first 100 matches", result);
    }

    [Theory]
    [InlineData("/etc/*")]
    [InlineData("../**")]
    [InlineData("a/../../b.txt")]
    [InlineData("~/notes.txt")]
    [InlineData("C:/Windows/*")]
    public async Task Grep_RefusesAnIncludePatternThatNamesARootOrClimbsOutOfTheWorkingDirectory(string include)
    {
        Write("a.txt", "needle");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => _tools.GrepSearchAsync("needle", include, cancellationToken: Ct));

        Assert.Contains("outside the working directory", error.Message);
    }

    [Fact]
    public async Task Grep_SkipsAFileItCannotOpen_AndCountsIt()
    {
        Write("a.txt", "needle ok");
        Write("locked.txt", "needle in a locked file");
        using var lockHandle = new FileStream(Path.Combine(_root, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await _tools.GrepSearchAsync("needle", cancellationToken: Ct);

        Assert.Contains("a.txt", result);
        Assert.Contains("1 file(s) could not be read", result);
    }

    [Fact]
    public async Task Grep_WithExactlyTheLimit_DoesNotWarn()
    {
        Write("a.txt", string.Join('\n', Enumerable.Range(0, 100).Select(i => $"needle {i}")));

        var result = await _tools.GrepSearchAsync("needle", cancellationToken: Ct);

        Assert.DoesNotContain("showing the first", result);
    }

    [Fact]
    public async Task Grep_SkipsBinaryFilesHiddenAndTemporaryFolders_AndCutsLongLines()
    {
        File.WriteAllBytes(Path.Combine(_root, "image.dat"), [1, 2, 0, 3, .. "needle"u8.ToArray()]);
        Write(".git/config", "needle hidden");
        Write("node_modules/pkg/index.js", "needle dependency");
        Write("src/real.txt", "needle " + new string('x', 5000));

        var result = await _tools.GrepSearchAsync("needle", "**/*", cancellationToken: Ct);

        Assert.Contains("real.txt", result);
        Assert.DoesNotContain("image.dat", result);
        Assert.DoesNotContain(".git", result);
        Assert.DoesNotContain("node_modules", result);
        Assert.Contains("[line cut: 5007 characters, limit 4000]", result);
        Assert.True(result.Length < 4_700);
    }

    [Fact]
    public async Task Grep_ReachesAHiddenFolderThePatternNamesExplicitly()
    {
        Write(".notes/a.txt", "needle");

        var result = await _tools.GrepSearchAsync("needle", ".notes/**", cancellationToken: Ct);

        Assert.Contains("a.txt", result);
    }

    [Fact]
    public void ListDirectory_StopsAtTheEntryLimitWithAWarning()
    {
        for (var i = 0; i < 520; i++)
        {
            File.WriteAllText(Path.Combine(_root, $"f{i:000}.txt"), "x");
        }

        var result = _tools.ListDirectory(".");

        Assert.Contains("listing stopped after 500 entries", result);
        Assert.Equal(500, result.Split('\n').Count(line => line.Contains(".txt")));
    }

    [Fact]
    public async Task ReadFile_CutsAVeryLongLine()
    {
        Write("long.txt", new string('y', 5000));

        var result = await _tools.ReadFileAsync("long.txt", cancellationToken: Ct);

        Assert.Contains("[line cut: 5000 characters, limit 4000]", result);
    }

    [Fact]
    public async Task ReplaceText_KeepsTheByteOrderMark_AndWithoutOneStaysWithout()
    {
        File.WriteAllText(Path.Combine(_root, "bom.txt"), "one two", new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(_root, "plain.txt"), "one two", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "wide.txt"), "one two", Encoding.Unicode);

        await _tools.ReplaceTextAsync("bom.txt", "two", "three", Ct);
        await _tools.ReplaceTextAsync("plain.txt", "two", "three", Ct);
        await _tools.ReplaceTextAsync("wide.txt", "two", "three", Ct);

        var bom = File.ReadAllBytes(Path.Combine(_root, "bom.txt"));
        Assert.True(bom is [0xEF, 0xBB, 0xBF, ..]);
        Assert.Equal("one three", Encoding.UTF8.GetString(bom, 3, bom.Length - 3));
        var plain = File.ReadAllBytes(Path.Combine(_root, "plain.txt"));
        Assert.Equal("one three", Encoding.UTF8.GetString(plain));
        var wide = File.ReadAllBytes(Path.Combine(_root, "wide.txt"));
        Assert.True(wide is [0xFF, 0xFE, ..]);
        Assert.Equal("one three", Encoding.Unicode.GetString(wide, 2, wide.Length - 2));
    }
}
