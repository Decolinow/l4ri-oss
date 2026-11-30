using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>The export state store contract against the in-memory store (no infrastructure).</summary>
public sealed class InMemoryUsageExportStateStoreContractTests
{
    [Fact]
    public Task ADayStateRoundTripsFieldByField() => UsageExportStateStoreContract.ADayStateRoundTripsFieldByFieldAsync(new InMemoryUsageExportStateStore());

    [Fact]
    public Task ANullRolledAtStaysNull() => UsageExportStateStoreContract.ANullRolledAtStaysNullAsync(new InMemoryUsageExportStateStore());

    [Fact]
    public Task ASaveReplacesTheStateOfTheSameDayAndDataset() => UsageExportStateStoreContract.ASaveReplacesTheStateOfTheSameDayAndDatasetAsync(new InMemoryUsageExportStateStore());

    [Fact]
    public Task ListsHonourTheRangeAndTheTenant() => UsageExportStateStoreContract.ListsHonourTheRangeAndTheTenantAsync(new InMemoryUsageExportStateStore());

    [Fact]
    public Task InvalidatingDeletesTheDaysOfEveryDatasetAndOnlyThose() => UsageExportStateStoreContract.InvalidatingDeletesTheDaysOfEveryDatasetAndOnlyThoseAsync(new InMemoryUsageExportStateStore());

    [Fact]
    public Task TheStatusRoundTripsAndIsEmptyForAnUnknownTenant() => UsageExportStateStoreContract.TheStatusRoundTripsAndIsEmptyForAnUnknownTenantAsync(new InMemoryUsageExportStateStore());
}
