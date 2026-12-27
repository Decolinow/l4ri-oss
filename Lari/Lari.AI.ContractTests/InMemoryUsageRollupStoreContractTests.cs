using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>The rollup store contract against the in-memory store (no infrastructure).</summary>
public sealed class InMemoryUsageRollupStoreContractTests
{
    [Fact]
    public Task RowsRoundTripFieldByField() => UsageRollupStoreContract.RowsRoundTripFieldByFieldAsync(new InMemoryUsageRollupStore());

    [Fact]
    public Task SumsMatchTheFoldOfTheRows() => UsageRollupStoreContract.SumsMatchTheFoldOfTheRowsAsync(new InMemoryUsageRollupStore());

    [Fact]
    public Task MergedRowsGiveTheSameReport() => UsageRollupStoreContract.MergedRowsGiveTheSameReportAsync(new InMemoryUsageRollupStore());

    [Fact]
    public Task AnEmptyDayIsADay() => UsageRollupStoreContract.AnEmptyDayIsADayAsync(new InMemoryUsageRollupStore());

    [Fact]
    public Task ReReplaceClearsDirtyAndSwapsTheRows() => UsageRollupStoreContract.ReReplaceClearsDirtyAndSwapsTheRowsAsync(new InMemoryUsageRollupStore());

    [Fact]
    public Task MarkDirtyOfAnUnknownDayIsIgnored() => UsageRollupStoreContract.MarkDirtyOfAnUnknownDayIsIgnoredAsync(new InMemoryUsageRollupStore());

    [Fact]
    public Task ASchemaVersionMismatchReadsAsNotClean() => UsageRollupStoreContract.ASchemaVersionMismatchReadsAsNotCleanAsync(new InMemoryUsageRollupStore());

    [Fact]
    public Task ListsHonourTheRangeAndTheTenant() => UsageRollupStoreContract.ListsHonourTheRangeAndTheTenantAsync(new InMemoryUsageRollupStore());

    [Fact]
    public Task TenantStateRoundTrips() => UsageRollupStoreContract.TenantStateRoundTripsAsync(new InMemoryUsageRollupStore());

    [Fact]
    public Task ReplaceIsAtomicUnderAConcurrentReader() => UsageRollupStoreContract.ReplaceIsAtomicUnderAConcurrentReaderAsync(new InMemoryUsageRollupStore());
}
