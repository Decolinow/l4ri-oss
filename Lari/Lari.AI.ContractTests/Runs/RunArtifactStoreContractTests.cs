using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Runs;

/// <summary>
/// Behavioral contract every <see cref="IRunArtifactStore"/> adapter must satisfy, independent of backing storage: the records
/// are scoped by tenant and run, a file id recorded for one run is unknown to every other run and tenant, and a repeated record
/// is harmless. See <see cref="RunCheckpointStoreContractTests"/> for the subclassing pattern.
/// </summary>
public abstract class RunArtifactStoreContractTests : IAsyncLifetime
{
    private IRunArtifactStore? _store;

    protected abstract Task<IRunArtifactStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static RunArtifactRecord Record(string tenant, AgentRunId run, string fileId, DateTimeOffset? created = null, string path = "artifacts/report.md") =>
        new(tenant, run, fileId, "report.md", path, 12, "ABCDEF0123456789", "owner-1", "session-1", created ?? DateTimeOffset.UtcNow);

    [Fact]
    public async Task AddRangeAsync_StoresTheRecordsAndTheyReadBackWithEveryField()
    {
        var store = RequireStore();
        var run = AgentRunId.Create();
        var created = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);

        await store.AddRangeAsync([Record("t1", run, "f1", created)], TestContext.Current.CancellationToken);

        var read = await store.GetAsync("t1", run, "f1", TestContext.Current.CancellationToken);
        Assert.NotNull(read);
        Assert.Equal("report.md", read.Name);
        Assert.Equal("artifacts/report.md", read.WorkspacePath);
        Assert.Equal(12, read.Bytes);
        Assert.Equal("ABCDEF0123456789", read.Sha256);
        Assert.Equal("owner-1", read.OwnerUserId);
        Assert.Equal("session-1", read.SessionId);
        Assert.Equal(created, read.CreatedAt.ToUniversalTime());
    }

    [Fact]
    public async Task AddRangeAsync_AnArtifactWithoutASessionReadsBackWithANullSession()
    {
        var store = RequireStore();
        var run = AgentRunId.Create();

        await store.AddRangeAsync([Record("t1", run, "f1") with { SessionId = null }], TestContext.Current.CancellationToken);

        Assert.Null((await store.GetAsync("t1", run, "f1", TestContext.Current.CancellationToken))!.SessionId);
    }

    [Fact]
    public async Task AddRangeAsync_ARepeatedRecordIsHarmlessAndKeepsTheFirst()
    {
        var store = RequireStore();
        var run = AgentRunId.Create();

        await store.AddRangeAsync([Record("t1", run, "f1")], TestContext.Current.CancellationToken);
        await store.AddRangeAsync([Record("t1", run, "f1") with { Bytes = 999 }], TestContext.Current.CancellationToken);

        Assert.Equal(12, (await store.GetAsync("t1", run, "f1", TestContext.Current.CancellationToken))!.Bytes);
        Assert.Single(await store.ListByRunAsync("t1", run, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListByRunAsync_ReturnsOnlyThatRunsFilesOldestFirst()
    {
        var store = RequireStore();
        var run = AgentRunId.Create();
        var other = AgentRunId.Create();
        var now = DateTimeOffset.UtcNow;
        await store.AddRangeAsync(
        [
            Record("t1", run, "second", now.AddMinutes(1), "artifacts/b.md"),
            Record("t1", run, "first", now, "artifacts/a.md"),
            Record("t1", other, "elsewhere", now)
        ], TestContext.Current.CancellationToken);

        var list = await store.ListByRunAsync("t1", run, TestContext.Current.CancellationToken);

        Assert.Equal(["first", "second"], list.Select(record => record.FileId));
    }

    [Fact]
    public async Task ReadsAreScopedByTenant_ARunOfAnotherTenantSeesNothing()
    {
        var store = RequireStore();
        var run = AgentRunId.Create();
        await store.AddRangeAsync([Record("t1", run, "f1")], TestContext.Current.CancellationToken);

        Assert.Empty(await store.ListByRunAsync("t2", run, TestContext.Current.CancellationToken));
        Assert.Null(await store.GetAsync("t2", run, "f1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetAsync_AFileIdRecordedForAnotherRunIsUnknown()
    {
        var store = RequireStore();
        var run = AgentRunId.Create();
        await store.AddRangeAsync([Record("t1", run, "f1")], TestContext.Current.CancellationToken);

        Assert.Null(await store.GetAsync("t1", AgentRunId.Create(), "f1", TestContext.Current.CancellationToken));
        Assert.Null(await store.GetAsync("t1", run, "missing", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RemoveCreatedBeforeAsync_RemovesOnlyOlderRecords()
    {
        var store = RequireStore();
        var run = AgentRunId.Create();
        var now = DateTimeOffset.UtcNow;
        await store.AddRangeAsync(
            [Record("t1", run, "old", now.AddHours(-48)), Record("t1", run, "new", now)], TestContext.Current.CancellationToken);

        var removed = await store.RemoveCreatedBeforeAsync(now.AddHours(-24), TestContext.Current.CancellationToken);

        Assert.True(removed >= 1);
        Assert.Null(await store.GetAsync("t1", run, "old", TestContext.Current.CancellationToken));
        Assert.NotNull(await store.GetAsync("t1", run, "new", TestContext.Current.CancellationToken));
    }

    private IRunArtifactStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}
