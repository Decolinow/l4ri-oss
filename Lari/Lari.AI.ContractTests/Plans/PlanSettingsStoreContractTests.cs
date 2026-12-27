using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Plans;

/// <summary>Behavioral contract of <see cref="IPlanSettingsStore"/>; return <c>null</c> to skip when the database is not reachable.</summary>
public abstract class PlanSettingsStoreContractTests
{
    protected abstract Task<IPlanSettingsStore?> CreateStoreAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Save_IsACompareAndSetPerTenant()
    {
        var store = await CreateStoreAsync();
        if (store is null) Assert.Skip("The plan settings store's backing infrastructure is not reachable.");

        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var settings = new PlanSettings(tenant, new PlanLimits { MaxPlanCostUsd = 7 }, PlanApprovalMode.WhenRisky);

        Assert.Null(await store!.GetAsync(tenant, Ct));
        var saved = await store.TrySaveAsync(settings, Ct);
        Assert.Equal(1, saved!.Version);
        Assert.Null(await store.TrySaveAsync(settings, Ct));
        Assert.Equal(2, (await store.TrySaveAsync(saved with { ApprovalMode = PlanApprovalMode.Always }, Ct))!.Version);
        Assert.Null(await store.TrySaveAsync(saved, Ct));
        var read = await store.GetAsync(tenant, Ct);
        Assert.Equal(7, read!.Defaults.MaxPlanCostUsd);
        Assert.Equal(PlanApprovalMode.Always, read.ApprovalMode);
    }
}
