using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

/// <summary>The per-file limit and the workspace quota of write_file and replace_text.</summary>
public sealed class FileSystemToolsQuotaTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public FileSystemToolsQuotaTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private FileSystemTools Tools(long maxFile, long maxWorkspace)
        => new(_dir, options: new FileSystemToolOptions { MaxFileBytes = maxFile, MaxWorkspaceBytes = maxWorkspace });

    [Fact]
    public void Defaults_AreTenMegabytesPerFileAndFiveHundredPerWorkspace()
    {
        var options = new FileSystemToolOptions();

        Assert.Equal(10L * 1024 * 1024, options.MaxFileBytes);
        Assert.Equal(500L * 1024 * 1024, options.MaxWorkspaceBytes);
    }

    [Fact]
    public async Task Write_OverThePerFileLimit_IsRefusedWithTheLimitAndNothingIsWritten()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(maxFile: 100, maxWorkspace: 0);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(
            () => tools.WriteFileAsync("big.txt", new string('a', 101), ct));

        Assert.Equal(ToolErrorCodes.InvalidArguments, error.ErrorCode);
        Assert.Contains("101 bytes", error.Message);
        Assert.Contains("100 bytes per file", error.Message);
        Assert.False(File.Exists(Path.Combine(_dir, "big.txt")));
        await tools.WriteFileAsync("ok.txt", new string('a', 100), ct);
    }

    [Fact]
    public async Task Write_PastTheTenantQuota_IsRefusedAcrossSessionsAndUsers_AndOtherTenantsAreNotAffected()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = new LocalAgentWorkspaceDirectory(_dir);
        var tools = new FileSystemTools(_dir, workspace,
            new FileSystemToolOptions { MaxFileBytes = 0, MaxWorkspaceBytes = 0, MaxTenantBytes = 100 });
        static ToolInvocationContext Call(string tenant, string user, string session)
            => new("call", "write_file", "{}", AgentRunId.Create(), tenant) { UserId = user, SessionId = session };
        await tools.WriteFileAsync("a.txt", new string('a', 60), ct, Call("tenant-a", "u1", "s1"));

        var error = await Assert.ThrowsAsync<ToolExecutionException>(
            () => tools.WriteFileAsync("b.txt", new string('b', 60), ct, Call("tenant-a", "u2", "s2")));

        Assert.Equal(ToolErrorCodes.ToolError, error.ErrorCode);
        Assert.Contains("tenant quota of 100 bytes", error.Message);
        Assert.DoesNotContain(_dir, error.Message);
        await tools.WriteFileAsync("a.txt", new string('a', 100), ct, Call("tenant-a", "u1", "s1"));
        await tools.WriteFileAsync("b.txt", new string('b', 60), ct, Call("tenant-b", "u2", "s2"));
    }

    [Fact]
    public async Task Write_RecordsTheWorkspaceUsage()
    {
        var ct = TestContext.Current.CancellationToken;
        var recorded = new List<(long Bytes, string? Scope)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Name == "lari.workspace.usage") current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            lock (recorded) recorded.Add((value, tags.ToArray().Single(tag => tag.Key == "scope").Value as string));
        });
        listener.Start();
        var tools = Tools(maxFile: 0, maxWorkspace: 10_000_000);

        await tools.WriteFileAsync("a.txt", new string('a', 4_242_421), ct);

        lock (recorded) Assert.Contains((4_242_421L, "session"), recorded);
    }

    [Fact]
    public async Task Write_CountsBytesNotCharacters()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(maxFile: 10, maxWorkspace: 0);

        await Assert.ThrowsAsync<ToolExecutionException>(() => tools.WriteFileAsync("a.txt", new string('é', 6), ct));
    }

    [Fact]
    public async Task Write_PastTheWorkspaceQuota_IsRefusedWithTheUsage()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(maxFile: 0, maxWorkspace: 100);
        await tools.WriteFileAsync("a.txt", new string('a', 60), ct);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(
            () => tools.WriteFileAsync("sub/b.txt", new string('b', 50), ct));

        Assert.Contains("quota of 100 bytes", error.Message);
        Assert.Contains("holds 60 bytes", error.Message);
        Assert.False(File.Exists(Path.Combine(_dir, "sub", "b.txt")));
    }

    [Fact]
    public async Task Write_OverwritingAFile_CountsOnlyTheGrowth()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(maxFile: 0, maxWorkspace: 100);
        await tools.WriteFileAsync("a.txt", new string('a', 90), ct);

        await tools.WriteFileAsync("a.txt", new string('c', 100), ct);

        Assert.Equal(100, new FileInfo(Path.Combine(_dir, "a.txt")).Length);
    }

    [Fact]
    public async Task Delete_FreesTheQuota()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(maxFile: 0, maxWorkspace: 100);
        await tools.WriteFileAsync("a.txt", new string('a', 90), ct);
        await Assert.ThrowsAsync<ToolExecutionException>(() => tools.WriteFileAsync("b.txt", new string('b', 20), ct));

        tools.DeleteFile("a.txt");

        await tools.WriteFileAsync("b.txt", new string('b', 20), ct);
    }

    [Fact]
    public async Task ReplaceText_GrowingTheFilePastTheLimits_IsRefusedAndTheFileIsKept()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(maxFile: 50, maxWorkspace: 0);
        await tools.WriteFileAsync("a.txt", "hello", ct);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(
            () => tools.ReplaceTextAsync("a.txt", "hello", new string('x', 60), ct));

        Assert.Contains("per file", error.Message);
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(_dir, "a.txt"), ct));
    }

    [Fact]
    public async Task ZeroOrNegativeLimits_TurnTheChecksOff()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = Tools(maxFile: 0, maxWorkspace: -1);

        await tools.WriteFileAsync("a.txt", new string('a', 5000), ct);
    }
}
