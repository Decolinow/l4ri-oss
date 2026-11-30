using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity.Domain;

public sealed class TenantStoreTests
{
    [Fact]
    public async Task CreateAsync_NormalizesId_AndListsFirstTenantFirst()
    {
        var store = new InMemoryTenantStore();
        var cancellationToken = TestContext.Current.CancellationToken;

        await store.CreateAsync(Tenant("  FIRST ", "First", isFirst: true), cancellationToken);
        await store.CreateAsync(Tenant("second", "Second"), cancellationToken);

        var tenants = await store.ListAsync(cancellationToken: cancellationToken);

        Assert.Equal(["first", "second"], tenants.Select(tenant => tenant.Id));
        Assert.True(tenants[0].IsFirst);
    }

    [Fact]
    public async Task CreateAsync_RejectsDuplicateTenant()
    {
        var store = new InMemoryTenantStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        await store.CreateAsync(Tenant("tenant-a", "Tenant A"), cancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.CreateAsync(Tenant("TENANT-A", "Duplicate"), cancellationToken).AsTask());
    }

    [Fact]
    public async Task CreateAsync_RejectsSecondFirstTenant()
    {
        var store = new InMemoryTenantStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        await store.CreateAsync(Tenant("first", "First", isFirst: true), cancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.CreateAsync(Tenant("second", "Second", isFirst: true), cancellationToken).AsTask());
    }

    [Fact]
    public async Task SoftDeleteAsync_RejectsFirstTenant_AndDeletesOtherTenantsSoftly()
    {
        var store = new InMemoryTenantStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        await store.CreateAsync(Tenant("first", "First", isFirst: true), cancellationToken);
        await store.CreateAsync(Tenant("second", "Second"), cancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.SoftDeleteAsync("first", cancellationToken).AsTask());
        Assert.True(await store.SoftDeleteAsync("second", cancellationToken));
        var activeTenants = await store.ListAsync(cancellationToken: cancellationToken);
        Assert.Single(activeTenants);
        Assert.Equal("first", activeTenants[0].Id);
        Assert.Equal(TenantStatus.Deleted, (await store.GetAsync("second", cancellationToken))!.Status);
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Deleted)]
    public async Task UpdateAsync_RejectsSuspendingOrDeletingTheFirstTenant_ButAllowsOtherTenants(TenantStatus status)
    {
        var store = new InMemoryTenantStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        var first = await store.CreateAsync(Tenant("first", "First", isFirst: true), cancellationToken);
        var second = await store.CreateAsync(Tenant("second", "Second"), cancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.UpdateAsync(first with { Status = status }, cancellationToken).AsTask());
        Assert.Equal(TenantStatus.Active, (await store.GetAsync("first", cancellationToken))!.Status);

        // Renaming the first tenant while it stays active, and changing another tenant's status, are allowed.
        await store.UpdateAsync(first with { DisplayName = "Renamed" }, cancellationToken);
        await store.UpdateAsync(second with { Status = status }, cancellationToken);
        Assert.Equal(status, (await store.GetAsync("second", cancellationToken))!.Status);
    }

    [Fact]
    public async Task GlobalSettings_UsesOptimisticConcurrency_AndProtectsFirstTenant()
    {
        var store = new InMemoryGlobalSystemSettingsStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        var initial = await store.GetAsync(cancellationToken);

        await store.UpsertAsync(
            initial with { TenantMode = TenantMode.MultiTenant },
            initial.Version,
            cancellationToken);

        var updated = await store.GetAsync(cancellationToken);
        Assert.Equal(TenantMode.MultiTenant, updated.TenantMode);
        Assert.Equal(initial.Version + 1, updated.Version);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.UpsertAsync(updated, initial.Version, cancellationToken).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.UpsertAsync(
                updated with { FirstTenantId = "another" },
                updated.Version,
                cancellationToken).AsTask());
    }

    private static Tenant Tenant(
        string id,
        string displayName,
        bool isFirst = false)
        => new(
            id,
            displayName,
            TenantStatus.Active,
            isFirst,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
}
