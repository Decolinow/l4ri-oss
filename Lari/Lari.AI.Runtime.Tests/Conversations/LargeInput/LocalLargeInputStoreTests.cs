using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Tests.Tools;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.LargeInput;

public sealed class LocalLargeInputStoreTests
{
    private static readonly string Session = Guid.NewGuid().ToString();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "l4ri-large-input-store", Guid.NewGuid().ToString("N"));
    private readonly MutableClock _clock = new(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
    private readonly LocalAgentWorkspaceDirectory _workspace;
    private readonly ChatInputOptions _options = new() { LargeInputRetention = TimeSpan.FromDays(30), MaxLineCharacters = 300 };
    private readonly LocalLargeInputStore _store;
    private readonly FileSystemTools _tools;

    public LocalLargeInputStoreTests()
    {
        _workspace = new LocalAgentWorkspaceDirectory(_root);
        _store = new LocalLargeInputStore(_workspace, _options, _clock);
        _tools = new FileSystemTools(_root, _workspace);
    }

    private static ToolInvocationContext Context(string tenant, string user, string session)
        => new("call-1", "read_file", "{}", AgentRunId.Create(), tenant) { UserId = user, SessionId = session };

    private static string Text(int lines)
        => string.Concat(Enumerable.Range(1, lines).Select(index => $"Row {index:D5} some content for the saved message\n"));

    [Fact]
    public async Task ThePathInTheNotice_IsAcceptedByReadFile_FindInFile_GrepSearch_AndGetFileInfo()
    {
        var saved = await _store.SaveAsync(Text(3_000), "tenant-a", "user-1", Session, TestContext.Current.CancellationToken);
        var context = Context("tenant-a", "user-1", Session);

        var read = await _tools.ReadFileAsync(saved.ReadPath, 1_500, 1_504, TestContext.Current.CancellationToken, context).Text();
        var find = await _tools.FindInFileAsync(saved.ReadPath, "Row 02999", false, 0, 5, TestContext.Current.CancellationToken, context);
        var grep = await _tools.GrepSearchAsync("Row 00007", saved.ReadPath, false, TestContext.Current.CancellationToken, context);
        var info = await _tools.GetFileInfoAsync(saved.ReadPath, TestContext.Current.CancellationToken, context);

        Assert.Contains("Row 01500", read, StringComparison.Ordinal);
        Assert.Contains("Row 01504", read, StringComparison.Ordinal);
        Assert.DoesNotContain("Row 01505", read, StringComparison.Ordinal);
        Assert.Contains("Row 02999", find, StringComparison.Ordinal);
        Assert.Contains("Row 00007", grep, StringComparison.Ordinal);
        Assert.Contains("3000", info, StringComparison.Ordinal);
        Assert.Equal(3_000, saved.Lines);
        Assert.Equal(Text(3_000).Length, saved.Characters);
    }

    [Fact]
    public async Task ANormalizedCopyReadsInPieces_WhateverTheShapeOfTheText()
    {
        var text = string.Concat(Enumerable.Range(0, 30_000).Select(index => $"w{index:D5} "));
        var saved = await _store.SaveAsync(text, "tenant-a", "user-1", Session, TestContext.Current.CancellationToken);

        var read = await _tools.ReadFileAsync(saved.ReadPath, 1, saved.LinesPerRead, TestContext.Current.CancellationToken, Context("tenant-a", "user-1", Session)).Text();

        Assert.True(read.Length < 16_000, $"One suggested read returned {read.Length} characters.");
        Assert.Contains("w00000", read, StringComparison.Ordinal);
        Assert.True(saved.Wrapped);
    }

    [Theory]
    [InlineData("tenant-b", "user-1", true)]
    [InlineData("tenant-a", "user-2", true)]
    [InlineData("tenant-a", "user-1", false)]
    public async Task AnotherTenantOrUser_CannotReadTheFileThroughTheFileTools(string tenant, string user, bool otherSession)
    {
        var saved = await _store.SaveAsync(Text(50), "tenant-a", "user-1", Session, TestContext.Current.CancellationToken);
        var session = otherSession ? Session : Guid.NewGuid().ToString();

        var read = await _tools.ReadFileAsync(saved.ReadPath, 1, 5, TestContext.Current.CancellationToken, Context(tenant, user, session)).Text();

        Assert.StartsWith("Error: File not found", read, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../chat-input/x.txt")]
    [InlineData("chat-input/../../other.txt")]
    [InlineData("../../../../etc/passwd")]
    public async Task APathThatLeavesTheSessionWorkspace_IsRefused(string path)
    {
        await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, TestContext.Current.CancellationToken);

        var read = await _tools.ReadFileAsync(path, 1, 5, TestContext.Current.CancellationToken, Context("tenant-a", "user-1", Session)).Text();

        Assert.StartsWith("Error: Access denied", read, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSavedMessageIsTheOnlyCopy_AndTheWriteToolsRefuseTheChatInputFolder()
    {
        var ct = TestContext.Current.CancellationToken;
        var text = Text(20);
        var saved = await _store.SaveAsync(text, "tenant-a", "user-1", Session, ct);
        var context = Context("tenant-a", "user-1", Session);

        Assert.StartsWith("Error: Access denied", await _tools.WriteFileAsync(saved.ReadPath, "tampered", ct, context).Text(), StringComparison.Ordinal);
        Assert.StartsWith("Error: Access denied", await _tools.WriteFileAsync("chat-input/another.txt", "x", ct, context).Text(), StringComparison.Ordinal);
        Assert.StartsWith("Error: Access denied", await _tools.ReplaceTextAsync(saved.ReadPath, "Row 00001", "Row 99999", ct, context).Text(), StringComparison.Ordinal);
        Assert.StartsWith("Error: Access denied", ToolText.Run(() => _tools.DeleteFile(saved.ReadPath, context)), StringComparison.Ordinal);
        Assert.StartsWith("Error: Access denied", ToolText.Run(() => _tools.Move(saved.ReadPath, "moved.txt", context)), StringComparison.Ordinal);
        Assert.StartsWith("Error: Access denied", ToolText.Run(() => _tools.Move("mine.txt", "chat-input/mine.txt", context)), StringComparison.Ordinal);
        Assert.StartsWith("Error: Access denied", await _tools.WriteFileAsync("CHAT-INPUT/x.txt", "x", ct, context).Text(), StringComparison.Ordinal);

        var content = await _store.ReadAsync(saved.FileId, "tenant-a", "user-1", Session, ct);
        Assert.Equal(text, content!.Text);
        Assert.False(content.ModifiedSinceSent);

        // Reading, searching and writing anywhere else stay allowed.
        Assert.Contains("Row 00001", await _tools.ReadFileAsync(saved.ReadPath, 1, 2, ct, context), StringComparison.Ordinal);
        Assert.Contains("Row 00007", await _tools.GrepSearchAsync("Row 00007", saved.ReadPath, false, ct, context), StringComparison.Ordinal);
        Assert.StartsWith("Successfully wrote", await _tools.WriteFileAsync("notes/mine.txt", "my notes", ct, context), StringComparison.Ordinal);

        // There is no second copy: the only file that holds the text is the one in the tool root.
        var holders = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("Row 00001", StringComparison.Ordinal)).ToArray();
        Assert.Single(holders);
        Assert.EndsWith(saved.FileName, holders[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSavedFileIsReadOnlyOnDisk()
    {
        var saved = await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, TestContext.Current.CancellationToken);

        var path = Path.Combine(_workspace.GetSessionDirectory("tenant-a", "user-1", Session), saved.ReadPath);

        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public async Task AFileThatChangedAfterItWasSaved_IsStillReturned_WithTheModifiedFlag()
    {
        var ct = TestContext.Current.CancellationToken;
        var saved = await _store.SaveAsync(Text(10), "tenant-a", "user-1", Session, ct);
        var path = Path.Combine(_workspace.GetSessionDirectory("tenant-a", "user-1", Session), saved.ReadPath);

        File.SetAttributes(path, FileAttributes.Normal); // what a privileged process could still do
        await File.WriteAllTextAsync(path, "somebody changed this", ct);
        var changed = await _store.ReadAsync(saved.FileId, "tenant-a", "user-1", Session, ct);

        Assert.Equal("somebody changed this", changed!.Text);
        Assert.True(changed.ModifiedSinceSent);
    }

    [Fact]
    public async Task AMessageSavedByAnEarlierVersion_StillServesItsOriginal_WithoutTheFlag_AndIsRemovedWithTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        var saved = await _store.SaveAsync(Text(10), "tenant-a", "user-1", Session, ct);
        var metaPath = Directory.EnumerateFiles(Path.Combine(_root, "chat-inputs"), saved.FileId + ".meta.json", SearchOption.AllDirectories).Single();
        // The old layout: a metadata file without a hash, and the original beside it.
        var legacyOriginal = Path.Combine(Path.GetDirectoryName(metaPath)!, saved.FileId + ".txt");
        await File.WriteAllTextAsync(legacyOriginal, "the original text\r\nwith CRLF", ct);
        await File.WriteAllTextAsync(metaPath, $"{{\"FileId\":\"{saved.FileId}\",\"FileName\":\"{saved.FileName}\",\"CreatedAt\":\"{saved.CreatedAt:O}\",\"TenantId\":\"tenant-a\",\"UserId\":\"user-1\",\"SessionId\":\"{Session}\"}}", ct);

        var legacy = await _store.ReadAsync(saved.FileId, "tenant-a", "user-1", Session, ct);

        Assert.Equal("the original text\r\nwith CRLF", legacy!.Text);
        Assert.False(legacy.ModifiedSinceSent);
        Assert.True(await _store.ExistsAsync(saved.FileId, "tenant-a", "user-1", Session, ct));

        // Only the original and a metadata file without a hash remain: still served, and still removed by the sweep.
        File.SetAttributes(Path.Combine(_workspace.GetSessionDirectory("tenant-a", "user-1", Session), saved.ReadPath), FileAttributes.Normal);
        File.Delete(Path.Combine(_workspace.GetSessionDirectory("tenant-a", "user-1", Session), saved.ReadPath));
        Assert.Equal("the original text\r\nwith CRLF", (await _store.ReadAsync(saved.FileId, "tenant-a", "user-1", Session, ct))!.Text);
        _clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(1, await _store.CleanupExpiredAsync(ct));
        Assert.False(File.Exists(legacyOriginal));
        Assert.Null(await _store.ReadAsync(saved.FileId, "tenant-a", "user-1", Session, ct));
    }

    [Fact]
    public async Task Exists_IsFalseOnceTheRetentionRemovedTheFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var saved = await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
        Assert.True(await _store.ExistsAsync(saved.FileId, "tenant-a", "user-1", Session, ct));
        Assert.False(await _store.ExistsAsync(saved.FileId, "tenant-b", "user-1", Session, ct));
        Assert.False(await _store.ExistsAsync("not-a-guid", "tenant-a", "user-1", Session, ct));

        _clock.Advance(TimeSpan.FromDays(31));
        await _store.CleanupExpiredAsync(ct);

        Assert.False(await _store.ExistsAsync(saved.FileId, "tenant-a", "user-1", Session, ct));
    }

    [Fact]
    public async Task DeleteAsync_RemovesOneMessageAndItsCount()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
        var second = await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);

        Assert.True(await _store.DeleteAsync(first.FileId, "tenant-a", "user-1", Session, ct));
        Assert.False(await _store.DeleteAsync(first.FileId, "tenant-a", "user-1", Session, ct));
        Assert.False(await _store.DeleteAsync(second.FileId, "tenant-b", "user-1", Session, ct));

        Assert.False(File.Exists(Path.Combine(_workspace.GetSessionDirectory("tenant-a", "user-1", Session), first.ReadPath)));
        Assert.NotNull(await _store.ReadAsync(second.FileId, "tenant-a", "user-1", Session, ct));
        var usage = File.ReadAllText(Directory.EnumerateFiles(Path.Combine(_root, "chat-inputs"), "usage.json", SearchOption.AllDirectories).Single());
        Assert.Contains("\"files\":1", usage, StringComparison.Ordinal);
    }

    private LocalLargeInputStore StoreWith(ChatInputOptions options) => new(_workspace, options, _clock);

    [Fact]
    public async Task TheSessionFileCap_RefusesTheNextMessage_NamingTheKey_AndWritesNothingMore()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = StoreWith(new ChatInputOptions { MaxLargeInputFilesPerSession = 2 });
        await store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
        await store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
        var filesBefore = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Count();

        var exception = await Assert.ThrowsAsync<LargeInputQuotaExceededException>(
            () => store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct));

        Assert.Equal("Lari:Chat:MaxLargeInputFilesPerSession", exception.Cap);
        Assert.Equal(2, exception.Limit);
        Assert.Contains("MaxLargeInputFilesPerSession", exception.Message, StringComparison.Ordinal);
        Assert.Equal(filesBefore, Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Count());
        // Another session of the same user is not affected by the session cap.
        await store.SaveAsync(Text(5), "tenant-a", "user-1", Guid.NewGuid().ToString(), ct);
    }

    [Fact]
    public async Task TheSessionByteCap_CountsTheSavedBytes_AndAFreedMessageMakesRoom()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = StoreWith(new ChatInputOptions { MaxLargeInputBytesPerSession = 1024 * 1024, MaxLargeInputBytesPerUser = 4L * 1024 * 1024 });
        var big = new string('a', 600 * 1024);
        var first = await store.SaveAsync(big, "tenant-a", "user-1", Session, ct);

        var exception = await Assert.ThrowsAsync<LargeInputQuotaExceededException>(
            () => store.SaveAsync(big, "tenant-a", "user-1", Session, ct));
        Assert.Equal("Lari:Chat:MaxLargeInputBytesPerSession", exception.Cap);

        Assert.True(await store.DeleteAsync(first.FileId, "tenant-a", "user-1", Session, ct));
        await store.SaveAsync(big, "tenant-a", "user-1", Session, ct);
    }

    [Fact]
    public async Task TheUserByteCap_CountsEverySessionOfTheUser_NotOtherUsers()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = StoreWith(new ChatInputOptions { MaxLargeInputBytesPerSession = 1024 * 1024, MaxLargeInputBytesPerUser = 1024 * 1024 + 512 * 1024 });
        var big = new string('a', 600 * 1024);
        await store.SaveAsync(big, "tenant-a", "user-1", Session, ct);
        await store.SaveAsync(big, "tenant-a", "user-1", Guid.NewGuid().ToString(), ct);

        var exception = await Assert.ThrowsAsync<LargeInputQuotaExceededException>(
            () => store.SaveAsync(big, "tenant-a", "user-1", Guid.NewGuid().ToString(), ct));

        Assert.Equal("Lari:Chat:MaxLargeInputBytesPerUser", exception.Cap);
        await store.SaveAsync(big, "tenant-a", "user-2", Session, ct);
    }

    [Fact]
    public async Task TheCounters_SurviveARestart_AndAreRebuiltFromTheMetadataWhenTheirFileIsLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new ChatInputOptions { MaxLargeInputFilesPerSession = 2 };
        var first = StoreWith(options);
        await first.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
        await first.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);

        // A new instance (a restart) reads the counters from disk.
        await Assert.ThrowsAsync<LargeInputQuotaExceededException>(
            () => StoreWith(options).SaveAsync(Text(5), "tenant-a", "user-1", Session, ct));

        // Without the counter file the metadata decide.
        var usagePath = Directory.EnumerateFiles(Path.Combine(_root, "chat-inputs"), "usage.json", SearchOption.AllDirectories).Single();
        File.Delete(usagePath);
        await Assert.ThrowsAsync<LargeInputQuotaExceededException>(
            () => StoreWith(options).SaveAsync(Text(5), "tenant-a", "user-1", Session, ct));

        // A counter that disagrees with the metadata (a crash between the writes) is corrected the same way.
        File.WriteAllText(usagePath, "{\"files\":0,\"bytes\":0}");
        await Assert.ThrowsAsync<LargeInputQuotaExceededException>(
            () => StoreWith(options).SaveAsync(Text(5), "tenant-a", "user-1", Session, ct));
    }

    [Fact]
    public async Task TheRetentionSweepAndASessionDelete_ReleaseTheirShareOfTheCaps()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = StoreWith(new ChatInputOptions { MaxLargeInputFilesPerSession = 1 });
        await store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
        await Assert.ThrowsAsync<LargeInputQuotaExceededException>(() => store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct));

        _clock.Advance(TimeSpan.FromDays(31));
        await store.CleanupExpiredAsync(ct);
        await store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);

        await store.DeleteSessionAsync("tenant-a", "user-1", Session, ct);
        await store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
    }

    [Fact]
    public async Task TwoSimultaneousSaves_NeverTogetherExceedACap()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = StoreWith(new ChatInputOptions { MaxLargeInputFilesPerSession = 3 });

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            try
            {
                await store.SaveAsync(Text(20), "tenant-a", "user-1", Session, ct);
                return true;
            }
            catch (LargeInputQuotaExceededException)
            {
                return false;
            }
        }));

        Assert.Equal(3, results.Count(saved => saved));
        Assert.Equal(3, Directory.EnumerateFiles(Path.Combine(_root, "chat-inputs"), "*.meta.json", SearchOption.AllDirectories).Count());
        Assert.Equal(3, Directory.EnumerateFiles(_workspace.GetSessionDirectory("tenant-a", "user-1", Session), "message-*.txt", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public async Task ASaveThatFindsItsDirectoriesRemovedByASweep_CreatesThemAgainAndSucceeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LocalLargeInputStore(_workspace, _options, _clock)
        {
            AfterDirectoriesCreated = () =>
            {
                // What an hourly sweep that judged the session idle would do between the two steps of a save.
                foreach (var directory in Directory.EnumerateDirectories(Path.Combine(_root, "chat-inputs"), "*", SearchOption.AllDirectories).Reverse())
                    Directory.Delete(directory, recursive: true);
                Directory.Delete(Path.Combine(_workspace.GetSessionDirectory("tenant-a", "user-1", Session), "chat-input"), recursive: true);
            }
        };

        var saved = await store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);

        Assert.NotNull(await store.ReadAsync(saved.FileId, "tenant-a", "user-1", Session, ct));
    }

    [Fact]
    public async Task TheSweepLooksAtTheActivityAgainJustBeforeItRemovesTheDirectory()
    {
        var ct = TestContext.Current.CancellationToken;
        var saved = await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
        _clock.Advance(TimeSpan.FromDays(31));
        var sweepingStore = new LocalLargeInputStore(_workspace, _options, _clock);
        // The session is used again after the sweep judged it idle and removed its expired message.
        sweepingStore.BeforeSessionDirectoryDeleted = _ => sweepingStore.TouchSessionAsync("tenant-a", "user-1", Session, ct).GetAwaiter().GetResult();
        var metadataDirectory = Path.GetDirectoryName(Directory.EnumerateFiles(Path.Combine(_root, "chat-inputs"), "*.meta.json", SearchOption.AllDirectories).Single())!;

        await sweepingStore.CleanupExpiredAsync(ct);

        Assert.Null(await sweepingStore.ReadAsync(saved.FileId, "tenant-a", "user-1", Session, ct));
        Assert.True(Directory.Exists(metadataDirectory));
        Assert.True(File.Exists(Path.Combine(metadataDirectory, "activity.json")));
    }

    [Fact]
    public void Options_AcceptTheDefaults_AndRefuseValuesAboveTheCeilings()
    {
        Assert.Empty(new ChatInputOptions().Validate());
        Assert.Contains(new ChatInputOptions { InlineInputCharacters = 200_001, MaxInputCharacters = 5_000_000 }.Validate(), p => p.Contains("InlineInputCharacters", StringComparison.Ordinal));
        Assert.Empty(new ChatInputOptions { InlineInputCharacters = 200_000, MaxInputCharacters = 50_000_000 }.Validate());
        Assert.Contains(new ChatInputOptions { MaxInputCharacters = 50_000_001 }.Validate(), p => p.Contains("MaxInputCharacters", StringComparison.Ordinal));
        Assert.Contains(new ChatInputOptions { PreviewCharacters = 10_500, InlineInputCharacters = 12_000 }.Validate(), p => p.Contains("notice overhead", StringComparison.Ordinal));
        Assert.Empty(new ChatInputOptions { PreviewCharacters = 1_000, InlineInputCharacters = 2_600 }.Validate());
        Assert.Contains(new ChatInputOptions { PreviewCharacters = 1_000, InlineInputCharacters = 2_500 }.Validate(), p => p.Contains("notice overhead", StringComparison.Ordinal));
        Assert.Contains(new ChatInputOptions { MaxLargeInputBytesPerSession = 10 }.Validate(), p => p.Contains("MaxLargeInputBytesPerSession", StringComparison.Ordinal));
        Assert.Contains(new ChatInputOptions { MaxLargeInputBytesPerSession = 4L << 30, MaxLargeInputBytesPerUser = 2L << 30 }.Validate(), p => p.Contains("MaxLargeInputBytesPerUser", StringComparison.Ordinal));
        Assert.Contains(new ChatInputOptions { MaxLargeInputFilesPerSession = 0 }.Validate(), p => p.Contains("MaxLargeInputFilesPerSession", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Read_IsIsolatedPerTenantUserAndSession_AndRejectsABadId()
    {
        var saved = await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, TestContext.Current.CancellationToken);
        var ct = TestContext.Current.CancellationToken;

        Assert.NotNull(await _store.ReadAsync(saved.FileId, "tenant-a", "user-1", Session, ct));
        Assert.Null(await _store.ReadAsync(saved.FileId, "tenant-b", "user-1", Session, ct));
        Assert.Null(await _store.ReadAsync(saved.FileId, "tenant-a", "user-2", Session, ct));
        Assert.Null(await _store.ReadAsync(saved.FileId, "tenant-a", "user-1", Guid.NewGuid().ToString(), ct));
        Assert.Null(await _store.ReadAsync("../../meta", "tenant-a", "user-1", Session, ct));
        Assert.Null(await _store.ReadAsync(Guid.NewGuid().ToString("N"), "tenant-a", "user-1", Session, ct));
    }

    [Fact]
    public async Task TheSavedFileNames_DoNotMatchTheUploadOrToolOutputSweeps()
    {
        var saved = await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, TestContext.Current.CancellationToken);
        var files = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToArray();

        Assert.NotEmpty(files);
        Assert.DoesNotContain(files, file => file.EndsWith(".lari.json", StringComparison.Ordinal));
        Assert.DoesNotContain(files, file => file.Contains(".lari-temp", StringComparison.Ordinal));

        // Both existing sweeps run far in the future and leave the saved message alone.
        var later = new MutableClock(_clock.GetUtcNow().AddDays(5));
        await new LocalAgentFileStore(_root, TimeSpan.FromHours(1), later, workspaceDirectory: _workspace).CleanupExpiredAsync(TestContext.Current.CancellationToken);
        await new DefaultToolOutputMaterializer(_root, TimeSpan.FromHours(1), later, workspaceDirectory: _workspace).CleanupExpiredAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(await _store.ReadAsync(saved.FileId, "tenant-a", "user-1", Session, TestContext.Current.CancellationToken));
        Assert.Contains("Row 00001", await _tools.ReadFileAsync(saved.ReadPath, 1, 2, TestContext.Current.CancellationToken, Context("tenant-a", "user-1", Session)).Text(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cleanup_RemovesAnExpiredMessageOfAnInactiveSession_AndKeepsTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        var inactive = await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
        var otherSession = Guid.NewGuid().ToString();
        var active = await _store.SaveAsync(Text(5), "tenant-a", "user-1", otherSession, ct);

        _clock.Advance(TimeSpan.FromDays(29));
        Assert.Equal(0, await _store.CleanupExpiredAsync(ct));

        _clock.Advance(TimeSpan.FromDays(2));
        await _store.TouchSessionAsync("tenant-a", "user-1", otherSession, ct); // the user is still chatting in this one
        Assert.Equal(1, await _store.CleanupExpiredAsync(ct));

        Assert.Null(await _store.ReadAsync(inactive.FileId, "tenant-a", "user-1", Session, ct));
        Assert.StartsWith("Error: File not found", await _tools.ReadFileAsync(inactive.ReadPath, 1, 2, ct, Context("tenant-a", "user-1", Session)).Text(), StringComparison.Ordinal);
        Assert.NotNull(await _store.ReadAsync(active.FileId, "tenant-a", "user-1", otherSession, ct));
        Assert.Contains("Row 00001", await _tools.ReadFileAsync(active.ReadPath, 1, 2, ct, Context("tenant-a", "user-1", otherSession)).Text(), StringComparison.Ordinal);

        // Once that session also stops being used for the whole retention, its message goes too.
        _clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(1, await _store.CleanupExpiredAsync(ct));
        Assert.Null(await _store.ReadAsync(active.FileId, "tenant-a", "user-1", otherSession, ct));
    }

    [Fact]
    public async Task DeleteSession_RemovesEveryMessageOfThatSessionOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await _store.SaveAsync(Text(5), "tenant-a", "user-1", Session, ct);
        var second = await _store.SaveAsync(Text(6), "tenant-a", "user-1", Session, ct);
        var otherSession = Guid.NewGuid().ToString();
        var other = await _store.SaveAsync(Text(7), "tenant-a", "user-1", otherSession, ct);

        Assert.Equal(2, await _store.DeleteSessionAsync("tenant-a", "user-1", Session, ct));

        Assert.Null(await _store.ReadAsync(first.FileId, "tenant-a", "user-1", Session, ct));
        Assert.Null(await _store.ReadAsync(second.FileId, "tenant-a", "user-1", Session, ct));
        Assert.False(File.Exists(Path.Combine(_workspace.GetSessionDirectory("tenant-a", "user-1", Session), first.ReadPath)));
        Assert.NotNull(await _store.ReadAsync(other.FileId, "tenant-a", "user-1", otherSession, ct));
        Assert.Equal(0, await _store.DeleteSessionAsync("tenant-b", "user-1", otherSession, ct));
    }

    [Fact]
    public async Task Touch_OnASessionWithoutSavedMessages_WritesNothing()
    {
        await _store.TouchSessionAsync("tenant-a", "user-1", Session, TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(Path.Combine(_root, "chat-inputs")));
    }

    [Fact]
    public void TheStoreRefusesOptionsThatAreInvalid()
        => Assert.Throws<InvalidOperationException>(() => new LocalLargeInputStore(_workspace, new ChatInputOptions { PreviewCharacters = 5 }));

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
