using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// A failed retry of an idempotent save compensates only what the failing attempt created: a memory stored by an earlier
/// successful attempt is never deleted.
/// </summary>
public sealed class CompositeMemoryRetryCompensationTests
{
    private const string Key = "run-1:call-1";

    [Fact]
    public async Task FailedRetry_AfterASuccessfulAttempt_DeletesNothing()
    {
        var (service, first, second, third) = await CreateServiceAsync();
        var saved = await service.SaveAsync("tenant-a", "user-1", Command(Key), cancellationToken: TestContext.Current.CancellationToken);
        third.FailSaves = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SaveAsync("tenant-a", "user-1", Command(Key), cancellationToken: TestContext.Current.CancellationToken));

        Assert.All(new[] { first, second, third }, backend => Assert.Contains(saved.Id, backend.Stored.Keys));
        Assert.All(new[] { first, second, third }, backend => Assert.Empty(backend.DeletedIds));
    }

    [Fact]
    public async Task FailedFirstAttemptWithAKey_CompensatesTheBackendsItWrote()
    {
        var (service, first, second, third) = await CreateServiceAsync();
        third.FailSaves = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SaveAsync("tenant-a", "user-1", Command(Key), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(first.Stored);
        Assert.Empty(second.Stored);
        Assert.Single(first.DeletedIds);
        Assert.Single(second.DeletedIds);
    }

    [Fact]
    public async Task FailedRetry_DeletesOnlyTheBackendsTheRetryCreated()
    {
        var (service, first, second, third) = await CreateServiceAsync();
        // An earlier attempt stored the memory in the first backend only.
        var earlier = await new CompositeMemoryService([first]).SaveAsync(
            "tenant-a", "user-1", Command(Key), cancellationToken: TestContext.Current.CancellationToken);
        var id = earlier.Id;
        third.FailSaves = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SaveAsync("tenant-a", "user-1", Command(Key), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains(id, first.Stored.Keys);
        Assert.Empty(first.DeletedIds);
        Assert.Empty(second.Stored);
        Assert.Equal([id], second.DeletedIds);
    }

    [Fact]
    public async Task FailedRetry_OnABackendThatCannotTell_NeverDeletesAKeyedMemory()
    {
        var first = new StatefulMemoryBackend("first") { CanTell = false };
        var second = new StatefulMemoryBackend("second") { CanTell = false };
        var service = new CompositeMemoryService([first, second]);
        second.FailSaves = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SaveAsync("tenant-a", "user-1", Command(Key), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(first.DeletedIds);
    }

    [Fact]
    public async Task FailedSaveWithoutAKey_CompensatesEveryWrittenBackend()
    {
        var first = new StatefulMemoryBackend("first") { CanTell = false };
        var second = new StatefulMemoryBackend("second");
        second.FailSaves = true;
        var service = new CompositeMemoryService([first, second]);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SaveAsync("tenant-a", "user-1", Command(null), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Single(first.DeletedIds);
        Assert.Empty(first.Stored);
    }

    private static async Task<(CompositeMemoryService Service, StatefulMemoryBackend First, StatefulMemoryBackend Second, StatefulMemoryBackend Third)>
        CreateServiceAsync()
    {
        var first = new StatefulMemoryBackend("first", ModuleCategory.VectorStorage);
        var second = new StatefulMemoryBackend("second", ModuleCategory.VectorStorage);
        var third = new StatefulMemoryBackend("third", ModuleCategory.VectorStorage);
        var registry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "qdrant", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [first, second, third],
            moduleRegistry: registry,
            moduleEnablementStore: enablement);
        return (service, first, second, third);
    }

    private static SaveMemoryCommand Command(string? idempotencyKey)
        => new(
            "Prefers concise answers.",
            "session-1",
            "run-1",
            "preference",
            4,
            "Useful in future conversations")
        {
            IdempotencyKey = idempotencyKey
        };
}

/// <summary>A backend with real state: it can fail its saves and answers whether it holds an id.</summary>
internal sealed class StatefulMemoryBackend(string name, ModuleCategory? requiredCategory = null) : IMemoryBackend
{
    public string BackendName => name;
    public ModuleCategory? RequiredCategory => requiredCategory;
    public Dictionary<string, UserMemory> Stored { get; } = [];
    public List<string> DeletedIds { get; } = [];
    public bool FailSaves { get; set; }
    public bool CanTell { get; init; } = true;

    public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
    {
        if (FailSaves)
        {
            throw new NotSupportedException("Simulated backend failure.");
        }

        Stored[memory.Id] = memory;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId, string userId, string query, string? sessionId, int limit,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

    public Task<bool> DeleteAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
    {
        DeletedIds.Add(memoryId);
        return Task.FromResult(Stored.Remove(memoryId));
    }

    public Task<bool?> ExistsAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
        => Task.FromResult<bool?>(CanTell ? Stored.ContainsKey(memoryId) : null);
}
