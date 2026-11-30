using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Retrieval;

/// <summary>
/// Behavioral contract every <see cref="IRagCleanupStore"/> must satisfy: tenant isolation, idempotent enqueue,
/// completion, failure recording and oldest-first listing with a limit.
/// </summary>
public abstract class RagCleanupStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly List<(Guid Id, string Tenant)> _tasks = [];
    private IRagCleanupStore? _store;

    protected abstract Task<IRagCleanupStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public async ValueTask DisposeAsync()
    {
        if (_store is not null)
        {
            foreach (var (id, tenant) in _tasks)
            {
                try
                {
                    await _store.CompleteAsync(id, tenant);
                }
                catch
                {
                    // Best-effort cleanup of shared test infrastructure.
                }
            }
        }

        await DisposeStoreAsync();
    }

    [Fact]
    public async Task Enqueue_IsListedForItsTenantOnly()
    {
        var store = RequireStore();
        var tenantA = NewTenant();
        var tenantB = NewTenant();
        var task = Track(NewTask(tenantA));
        await store.EnqueueAsync(task, Ct);

        var listedA = await store.ListAsync(tenantA, 10, Ct);

        Assert.Equal(task.Id, Assert.Single(listedA).Id);
        Assert.Empty(await store.ListAsync(tenantB, 10, Ct));
    }

    [Fact]
    public async Task Complete_RemovesTheTaskOnceAndRefusesTheWrongTenant()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var task = Track(NewTask(tenant));
        await store.EnqueueAsync(task, Ct);

        Assert.False(await store.CompleteAsync(task.Id, NewTenant(), Ct));
        Assert.Single(await store.ListAsync(tenant, 10, Ct));

        Assert.True(await store.CompleteAsync(task.Id, tenant, Ct));
        Assert.False(await store.CompleteAsync(task.Id, tenant, Ct));
        Assert.Empty(await store.ListAsync(tenant, 10, Ct));
    }

    [Fact]
    public async Task Enqueue_WithAnExistingId_ReplacesTheTaskIncludingAttemptsAndError()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var original = Track(NewTask(tenant));
        await store.EnqueueAsync(original, Ct);
        await store.RecordFailureAsync(original.Id, tenant, "first failure", Ct);

        await store.EnqueueAsync(original with { Attempts = 0, LastError = null, VectorStoreName = "replaced" }, Ct);

        var task = Assert.Single(await store.ListAsync(tenant, 10, Ct));
        Assert.Equal(0, task.Attempts);
        Assert.Null(task.LastError);
        Assert.Equal("replaced", task.VectorStoreName);
    }

    [Fact]
    public async Task RecordFailure_IncrementsAttemptsStoresTheErrorAndUpdatesTheTimestamp()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var task = Track(NewTask(tenant));
        await store.EnqueueAsync(task, Ct);

        await store.RecordFailureAsync(task.Id, tenant, "vector store unavailable", Ct);
        await store.RecordFailureAsync(task.Id, tenant, "still unavailable", Ct);

        var stored = Assert.Single(await store.ListAsync(tenant, 10, Ct));
        Assert.Equal(2, stored.Attempts);
        Assert.Equal("still unavailable", stored.LastError);
        Assert.True(stored.UpdatedAt > task.UpdatedAt);
        Assert.Equal(task.CreatedAt, stored.CreatedAt);
    }

    [Fact]
    public async Task RecordFailure_DoesNotChangeAnotherTenantsTask()
    {
        var store = RequireStore();
        var owner = NewTenant();
        var other = NewTenant();
        var task = Track(NewTask(owner));
        await store.EnqueueAsync(task, Ct);

        await store.RecordFailureAsync(task.Id, other, "intruder", Ct);

        var stored = Assert.Single(await store.ListAsync(owner, 10, Ct));
        Assert.Equal(0, stored.Attempts);
        Assert.Null(stored.LastError);
        Assert.Empty(await store.ListAsync(other, 10, Ct));
    }

    [Fact]
    public async Task List_ReturnsTheOldestFirstAndHonorsTheLimit()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var newest = Track(NewTask(tenant) with { CreatedAt = T0.AddMinutes(30) });
        var oldest = Track(NewTask(tenant) with { CreatedAt = T0 });
        var middle = Track(NewTask(tenant) with { CreatedAt = T0.AddMinutes(10) });
        await store.EnqueueAsync(newest, Ct);
        await store.EnqueueAsync(oldest, Ct);
        await store.EnqueueAsync(middle, Ct);

        var firstTwo = await store.ListAsync(tenant, 2, Ct);

        Assert.Equal([oldest.Id, middle.Id], firstTwo.Select(task => task.Id));
        Assert.Equal(3, (await store.ListAsync(tenant, 50, Ct)).Count);
    }

    [Fact]
    public async Task Task_RoundTripsEveryField()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var documentId = Guid.NewGuid();
        var task = Track(new RagCleanupTask
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            Kind = RagCleanupTaskKind.CollectionDelete,
            CollectionId = Guid.NewGuid(),
            VectorStoreName = "qdrant-main",
            EmbeddingModuleName = "openrouter",
            DocumentChunks = [new RagCleanupDocument(documentId, ["chunk-1", "chunk-2"])],
            Attempts = 3,
            LastError = "boom",
            CreatedAt = T0,
            UpdatedAt = T0.AddMinutes(5)
        });
        await store.EnqueueAsync(task, Ct);

        var loaded = Assert.Single(await store.ListAsync(tenant, 10, Ct));

        Assert.Equal(task.Id, loaded.Id);
        Assert.Equal(tenant, loaded.TenantId);
        Assert.Equal(RagCleanupTaskKind.CollectionDelete, loaded.Kind);
        Assert.Equal(task.CollectionId, loaded.CollectionId);
        Assert.Equal("qdrant-main", loaded.VectorStoreName);
        Assert.Equal("openrouter", loaded.EmbeddingModuleName);
        var document = Assert.Single(loaded.DocumentChunks);
        Assert.Equal(documentId, document.DocumentId);
        Assert.Equal(["chunk-1", "chunk-2"], document.ChunkIds);
        Assert.Equal(3, loaded.Attempts);
        Assert.Equal("boom", loaded.LastError);
        Assert.Equal(T0, loaded.CreatedAt);
        Assert.Equal(T0.AddMinutes(5), loaded.UpdatedAt);
    }

    protected IRagCleanupStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("The backing service is not reachable.");
        }

        return _store;
    }

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static string NewTenant() => $"tenant-{Guid.NewGuid():N}";

    protected RagCleanupTask Track(RagCleanupTask task)
    {
        _tasks.Add((task.Id, task.TenantId));
        return task;
    }

    protected static RagCleanupTask NewTask(string tenantId)
        => new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Kind = RagCleanupTaskKind.CollectionProvision,
            CollectionId = Guid.NewGuid(),
            VectorStoreName = "vector",
            CreatedAt = T0,
            UpdatedAt = T0
        };
}
