using System.Text;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Shared.Files;
using Lari.AI.Runtime.Tools.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Shared.Files;

/// <summary>A folder under the temp path that several sweepers (the replicas of a host) share, and a way to start two of them together.</summary>
public abstract class SharedFolderTestBase : IDisposable
{
    protected readonly string Root = Path.Combine(Path.GetTempPath(), "l4ri-shared-folder", Guid.NewGuid().ToString("N"));

    protected SharedFolderTestBase() => Directory.CreateDirectory(Root);

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }

    protected static string Touch(string path, DateTime? written = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        if (written is { } value) File.SetLastWriteTimeUtc(path, value);
        return path;
    }

    /// <summary>Runs both sweeps at the same moment, so that both list the folder before either has removed a file.</summary>
    protected static async Task<int[]> RunTwoAsync(Func<Task<int>> first, Func<Task<int>> second)
    {
        using var gate = new ManualResetEventSlim();
        var a = Task.Run(() => { gate.Wait(); return first(); });
        var b = Task.Run(() => { gate.Wait(); return second(); });
        gate.Set();
        return await Task.WhenAll(a, b);
    }

    protected sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}

/// <summary>The helper every retention sweep deletes through.</summary>
public sealed class SharedFolderTests : SharedFolderTestBase
{
    [Fact]
    public void TryDelete_RemovesTheFile_AndSaysSo()
    {
        var path = Touch(Path.Combine(Root, "a.txt"));

        Assert.True(SharedFolder.TryDelete(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void TryDelete_OfAFileThatIsAlreadyGone_IsFalseWithoutAnException()
    {
        Assert.False(SharedFolder.TryDelete(Path.Combine(Root, "missing.txt")));
        Assert.False(SharedFolder.TryDelete(Path.Combine(Root, "missing-folder", "missing.txt")));
    }

    [Fact]
    public void TryDelete_KeepsAFileYoungerThanTheCutoff_ThatWasListedAsExpired()
    {
        var cutoff = DateTime.UtcNow.AddHours(-1);
        var young = Touch(Path.Combine(Root, "young.txt"), DateTime.UtcNow);
        var old = Touch(Path.Combine(Root, "old.txt"), DateTime.UtcNow.AddHours(-2));

        Assert.False(SharedFolder.TryDelete(young, cutoff));
        Assert.True(File.Exists(young));
        Assert.True(SharedFolder.TryDelete(old, cutoff));
        Assert.False(File.Exists(old));
    }

    [Fact]
    public void TryDelete_RemovesAReadOnlyFile()
    {
        var path = Touch(Path.Combine(Root, "readonly.txt"));
        File.SetAttributes(path, FileAttributes.ReadOnly);

        Assert.True(SharedFolder.TryDelete(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task TryDelete_LeavesAFileThatAReaderHasOpen_ForTheNextPass()
    {
        var path = Touch(Path.Combine(Root, "open.txt"));
        await using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(SharedFolder.TryDelete(path));
            Assert.True(File.Exists(path));
        }

        Assert.True(SharedFolder.TryDelete(path));
    }

    [Fact]
    public async Task ManySweepersOfOneFile_RemoveItOnce()
    {
        for (var round = 0; round < 20; round++)
        {
            var path = Touch(Path.Combine(Root, $"race-{round}.txt"));
            using var gate = new ManualResetEventSlim();
            var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() => { gate.Wait(); return SharedFolder.TryDelete(path); })).ToArray();
            gate.Set();

            var results = await Task.WhenAll(tasks);

            Assert.Equal(1, results.Count(removed => removed));
            Assert.False(File.Exists(path));
        }
    }

    [Fact]
    public void TryDeleteDirectory_OfAMissingDirectory_IsFalse()
    {
        Assert.False(SharedFolder.TryDeleteDirectory(Path.Combine(Root, "missing"), recursive: true));
        var directory = Path.Combine(Root, "present");
        Directory.CreateDirectory(directory);
        Assert.True(SharedFolder.TryDeleteDirectory(directory, recursive: true));
    }
}

public sealed class AgentFileCleanupServiceTests : SharedFolderTestBase
{
    [Fact]
    public async Task TwoSweepersOnOneFolder_DeleteEachExpiredFileOnce_WithoutErrors()
    {
        var store = new LocalAgentFileStore(Root);
        var other = new LocalAgentFileStore(Root);
        const int count = 60;
        for (var index = 0; index < count; index++)
        {
            await using var content = new MemoryStream(Encoding.UTF8.GetBytes("content " + index));
            await store.SaveAsync(content, $"note-{index}.txt", "text/plain", "tenant-a", "user-a", TestContext.Current.CancellationToken);
        }

        foreach (var metadata in Directory.GetFiles(Root, "*.lari.json", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(metadata, DateTime.UtcNow.AddDays(-3));

        var deleted = await RunTwoAsync(
            () => store.CleanupExpiredAsync(TestContext.Current.CancellationToken),
            () => other.CleanupExpiredAsync(TestContext.Current.CancellationToken));

        Assert.Equal(count, deleted.Sum());
        Assert.Empty(Directory.GetFiles(Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DoesNotDeleteAFileYoungerThanTheRetention()
    {
        var store = new LocalAgentFileStore(Root, retention: TimeSpan.FromHours(24));
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("fresh"));
        var saved = await store.SaveAsync(content, "fresh.txt", "text/plain", "tenant-a", "user-a", TestContext.Current.CancellationToken);

        var deleted = await store.CleanupExpiredAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, deleted);
        Assert.True(File.Exists(Path.Combine(Root, saved.RelativePath.Replace('/', Path.DirectorySeparatorChar))));
    }
}

public sealed class ToolOutputCleanupServiceTests : SharedFolderTestBase
{
    [Fact]
    public async Task TwoSweepersOnOneFolder_DeleteEachExpiredFileOnce_WithoutErrors()
    {
        var outputRoot = Path.Combine(Root, ".lari-temp", "tool-output", "tenant", "run");
        const int count = 80;
        for (var index = 0; index < count; index++)
            Touch(Path.Combine(outputRoot, $"tool-{index}.txt"), DateTime.UtcNow.AddDays(-3));
        var fresh = Touch(Path.Combine(outputRoot, "fresh.txt"));
        var first = new DefaultToolOutputMaterializer(Root, retention: TimeSpan.FromHours(1));
        var second = new DefaultToolOutputMaterializer(Root, retention: TimeSpan.FromHours(1));

        var deleted = await RunTwoAsync(
            async () => await first.CleanupExpiredAsync(TestContext.Current.CancellationToken),
            async () => await second.CleanupExpiredAsync(TestContext.Current.CancellationToken));

        Assert.Equal(count, deleted.Sum());
        Assert.True(File.Exists(fresh));
    }
}

public sealed class LargeInputCleanupServiceTests : SharedFolderTestBase
{
    [Fact]
    public async Task TwoSweepersOnOneFolder_DeleteEachExpiredMessageOnce_WithoutErrors()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
        var workspace = new LocalAgentWorkspaceDirectory(Root);
        var options = new ChatInputOptions { LargeInputRetention = TimeSpan.FromDays(30) };
        var first = new LocalLargeInputStore(workspace, options, clock);
        var second = new LocalLargeInputStore(workspace, options, clock);
        const int sessions = 8;
        const int perSession = 5;
        for (var session = 0; session < sessions; session++)
        for (var message = 0; message < perSession; message++)
            await first.SaveAsync("message " + message, "tenant-a", "user-1", Guid.NewGuid().ToString(), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromDays(31));

        var deleted = await RunTwoAsync(
            () => first.CleanupExpiredAsync(TestContext.Current.CancellationToken),
            () => second.CleanupExpiredAsync(TestContext.Current.CancellationToken));

        Assert.Equal(sessions * perSession, deleted.Sum());
    }
}

public sealed class CliWorkspaceJanitorSharedFolderTests : SharedFolderTestBase
{
    [Fact]
    public async Task TwoSweepersOnOneFolder_RemoveEachStaleDirectory_WithoutErrors()
    {
        const int count = 40;
        for (var index = 0; index < count; index++)
        {
            var attempt = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            Touch(Path.Combine(attempt, "home", "mcp.json"));
            Directory.SetLastWriteTimeUtc(attempt, DateTime.UtcNow.AddHours(-3));
        }

        var fresh = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fresh);

        var removed = await RunTwoAsync(
            () => Task.FromResult(CliWorkspaceJanitor.Sweep(Root, TimeSpan.FromMinutes(15), DateTimeOffset.UtcNow)),
            () => Task.FromResult(CliWorkspaceJanitor.Sweep(Root, TimeSpan.FromMinutes(15), DateTimeOffset.UtcNow)));

        // A recursive directory delete is not one atomic step: both sweepers may count a directory they emptied together. None fails.
        Assert.InRange(removed.Sum(), count, 2 * count);
        Assert.True(Directory.Exists(fresh));
        Assert.Single(Directory.GetDirectories(Root));
    }

    [Fact]
    public async Task TwoSweepersOnOneSessionsFolder_RemoveEachSessionOnce()
    {
        var sessions = Path.Combine(Root, "sessions");
        const int count = 30;
        for (var index = 0; index < count; index++)
        {
            var id = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Path.Combine(sessions, id));
            Touch(Path.Combine(sessions, id + ".sealed"), DateTime.UtcNow.AddHours(-5));
            Directory.SetLastWriteTimeUtc(Path.Combine(sessions, id), DateTime.UtcNow.AddHours(-5));
        }

        var removed = await RunTwoAsync(
            () => Task.FromResult(CliWorkspaceJanitor.SweepSessions(Root, TimeSpan.FromHours(2), DateTimeOffset.UtcNow)),
            () => Task.FromResult(CliWorkspaceJanitor.SweepSessions(Root, TimeSpan.FromHours(2), DateTimeOffset.UtcNow)));

        // A recursive directory delete is not one atomic step: both sweepers may count a directory they emptied together. None fails.
        Assert.InRange(removed.Sum(), count, 2 * count);
        Assert.Empty(Directory.GetFileSystemEntries(sessions));
    }
}
