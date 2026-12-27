using System.Text;
using Lari.AI.Runtime.Agents.Files;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Files;

public sealed class LocalAgentFileStoreTests : IDisposable
{
    private readonly string _workingDirectory = Path.Combine(
        Path.GetTempPath(),
        $"lari-agent-files-{Guid.NewGuid():N}");
    private readonly LocalAgentFileStore _store;

    public LocalAgentFileStoreTests()
    {
        Directory.CreateDirectory(_workingDirectory);
        _store = new LocalAgentFileStore(_workingDirectory);
    }

    [Fact]
    public async Task SaveUpdateAndRead_IsTenantAndUserScoped()
    {
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("one\ntwo\nthree"));
        var saved = await _store.SaveAsync(
            content,
            "customer-notes.txt",
            "text/plain",
            "tenant-a",
            "user-a",
            TestContext.Current.CancellationToken);

        Assert.Equal(13, saved.SizeBytes);
        Assert.Equal(0, saved.LineCount);
        Assert.StartsWith("uploads/", saved.RelativePath, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(
            _workingDirectory,
            saved.RelativePath.Replace('/', Path.DirectorySeparatorChar))));

        var updated = await _store.UpdateLineCountAsync(
            saved.FileId,
            "tenant-a",
            "user-a",
            3,
            TestContext.Current.CancellationToken);
        Assert.Equal(3, updated!.LineCount);

        var readable = await _store.SaveReadableContentAsync(
            saved.FileId,
            "tenant-a",
            "user-a",
            "extracted one\nextracted two\nextracted three",
            TestContext.Current.CancellationToken);
        Assert.NotNull(readable!.ReadablePath);
        Assert.Equal(
            "extracted one\nextracted two\nextracted three",
            await File.ReadAllTextAsync(
                Path.Combine(
                    _workingDirectory,
                    readable.ReadablePath!.Replace('/', Path.DirectorySeparatorChar)),
                TestContext.Current.CancellationToken));
        Assert.Equal(
            readable.ReadablePath,
            (await _store.GetAsync(
                saved.FileId,
                "tenant-a",
                "user-a",
                TestContext.Current.CancellationToken))!.ReadablePath);

        Assert.Null(await _store.GetAsync(
            saved.FileId,
            "tenant-a",
            "user-b",
            TestContext.Current.CancellationToken));

        {
            await using var opened = await _store.OpenReadAsync(
                saved.FileId,
                "tenant-a",
                "user-a",
                TestContext.Current.CancellationToken);
            using var reader = new StreamReader(opened!);
            Assert.Equal("one\ntwo\nthree", await reader.ReadToEndAsync(
                TestContext.Current.CancellationToken));
        }

        Assert.True(await _store.DeleteAsync(
            saved.FileId,
            "tenant-a",
            "user-a",
            TestContext.Current.CancellationToken));
        Assert.Null(await _store.GetAsync(
            saved.FileId,
            "tenant-a",
            "user-a",
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AttachToSession_MovesUploadAndReturnsSessionRelativePaths()
    {
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("one\ntwo"));
        var saved = await _store.SaveAsync(
            content,
            "notes.txt",
            "text/plain",
            "tenant-a",
            "user-a",
            TestContext.Current.CancellationToken);
        var withReadableContent = await _store.SaveReadableContentAsync(
            saved.FileId,
            "tenant-a",
            "user-a",
            "normalized one\nnormalized two",
            TestContext.Current.CancellationToken);

        var attached = await _store.AttachToSessionAsync(
            saved.FileId,
            "tenant-a",
            "user-a",
            "session-a",
            TestContext.Current.CancellationToken);

        Assert.NotNull(withReadableContent?.ReadablePath);
        Assert.NotNull(attached);
        var workspace = new LocalAgentWorkspaceDirectory(_workingDirectory);
        var sessionRoot = workspace.GetSessionDirectory("tenant-a", "user-a", "session-a");
        Assert.StartsWith("uploads/", attached!.RelativePath, StringComparison.Ordinal);
        Assert.StartsWith("uploads/", attached.ReadablePath, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(
            sessionRoot,
            attached.RelativePath.Replace('/', Path.DirectorySeparatorChar))));
        Assert.True(File.Exists(Path.Combine(
            sessionRoot,
            attached.ReadablePath!.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Equal(
            attached.FileId,
            (await _store.GetAsync(
                saved.FileId,
                "tenant-a",
                "user-a",
                TestContext.Current.CancellationToken,
                sessionId: "session-a"))!.FileId);
        Assert.Null(await _store.GetAsync(
            saved.FileId,
            "tenant-a",
            "user-a",
            TestContext.Current.CancellationToken,
            sessionId: "another-session"));
    }

    [Fact]
    public async Task DetachFromSession_ReturnsTheUploadToStaging_SoAnotherSessionCanTakeIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("one\ntwo"));
        var saved = await _store.SaveAsync(content, "notes.txt", "text/plain", "tenant-a", "user-a", ct);
        await _store.SaveReadableContentAsync(saved.FileId, "tenant-a", "user-a", "normalized", ct);
        await _store.AttachToSessionAsync(saved.FileId, "tenant-a", "user-a", "session-a", ct);

        var detached = await _store.DetachFromSessionAsync(saved.FileId, "tenant-a", "user-a", "session-a", ct);

        Assert.NotNull(detached);
        Assert.Equal(saved.RelativePath, detached!.RelativePath);
        Assert.True(File.Exists(Path.Combine(_workingDirectory, detached.ReadablePath!.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Null(await _store.GetAsync(saved.FileId, "tenant-a", "user-a", ct, sessionId: "session-a"));
        Assert.NotNull(await _store.GetAsync(saved.FileId, "tenant-a", "user-a", ct));
        Assert.NotNull(await _store.AttachToSessionAsync(saved.FileId, "tenant-a", "user-a", "session-b", ct));
    }

    [Fact]
    public async Task DetachFromSession_DoesNothingForAFileTheSessionDoesNotHold()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("one"));
        var saved = await _store.SaveAsync(content, "notes.txt", "text/plain", "tenant-a", "user-a", ct);
        await _store.AttachToSessionAsync(saved.FileId, "tenant-a", "user-a", "session-a", ct);

        Assert.Null(await _store.DetachFromSessionAsync(saved.FileId, "tenant-a", "user-a", "session-b", ct));
        Assert.Null(await _store.DetachFromSessionAsync(saved.FileId, "tenant-a", "user-b", "session-a", ct));
        Assert.NotNull(await _store.GetAsync(saved.FileId, "tenant-a", "user-a", ct, sessionId: "session-a"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_workingDirectory))
        {
            Directory.Delete(_workingDirectory, recursive: true);
        }
    }
}
