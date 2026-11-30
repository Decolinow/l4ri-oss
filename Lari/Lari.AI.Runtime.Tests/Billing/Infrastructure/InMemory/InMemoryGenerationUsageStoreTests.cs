using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Infrastructure.InMemory;

public sealed class InMemoryGenerationUsageStoreTests
{
    private static GenerationUsageRecord CreateRecord(
        string tenantId = "tenant-1",
        string? userId = "user-1",
        string providerName = "openai-media",
        decimal totalCost = 0.04m,
        DateTimeOffset? createdAt = null) => new(
        Guid.CreateVersion7(),
        tenantId,
        new GenerationUsageLineItem("image-generate", providerName, 1, totalCost, totalCost, "USD"),
        userId,
        SessionId: null,
        createdAt ?? DateTimeOffset.UtcNow);

    [Fact]
    public async Task RecordAsync_ThenListAsync_RoundTrips()
    {
        var store = new InMemoryGenerationUsageStore();
        var record = CreateRecord();

        await store.RecordAsync(record, CancellationToken.None);
        var rows = await store.ListAsync(record.TenantId, cancellationToken: CancellationToken.None);

        Assert.Single(rows);
        Assert.Equal(record, rows[0]);
    }

    [Fact]
    public async Task ListAsync_FiltersByTenantUserProviderAndDateRange()
    {
        var store = new InMemoryGenerationUsageStore();
        var now = DateTimeOffset.UtcNow;
        var match = CreateRecord(tenantId: "tenant-1", userId: "user-1", providerName: "openai-media", createdAt: now);
        var otherTenant = CreateRecord(tenantId: "tenant-2", userId: "user-1", providerName: "openai-media", createdAt: now);
        var otherUser = CreateRecord(tenantId: "tenant-1", userId: "user-2", providerName: "openai-media", createdAt: now);
        var otherProvider = CreateRecord(tenantId: "tenant-1", userId: "user-1", providerName: "google-media", createdAt: now);
        var outOfRange = CreateRecord(tenantId: "tenant-1", userId: "user-1", providerName: "openai-media", createdAt: now.AddDays(-10));
        foreach (var record in new[] { match, otherTenant, otherUser, otherProvider, outOfRange })
        {
            await store.RecordAsync(record, CancellationToken.None);
        }

        var rows = await store.ListAsync(
            "tenant-1",
            userId: "user-1",
            providerName: "openai-media",
            since: now.AddMinutes(-1),
            cancellationToken: CancellationToken.None);

        Assert.Single(rows);
        Assert.Equal(match, rows[0]);
    }

    [Fact]
    public async Task ListAsync_WhenNothingRecorded_ReturnsEmpty()
    {
        var store = new InMemoryGenerationUsageStore();

        var rows = await store.ListAsync("tenant-1", cancellationToken: CancellationToken.None);

        Assert.Empty(rows);
    }
}
