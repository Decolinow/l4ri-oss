using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>A daily budget turns over at midnight of the tenant's time zone, not of UTC.</summary>
public sealed class BudgetTenantZoneTests
{
    private const string Tenant = "t1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 02:00 UTC on 15 December is 23:00 on 14 December in Sao Paulo.
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 2, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static async Task<decimal> UsedAsync(string? zone)
    {
        var budgets = new InMemoryBudgetStore();
        await budgets.UpsertAsync(new LariBudget(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Tokens, Limit: 1000, Period: BudgetPeriod.Daily), Ct);
        var ledger = new InMemoryEmbeddingUsageStore();
        // 20:00 UTC on the 14th (17:00 local), 01:00 UTC on the 15th (22:00 local, on the 14th) and 02:00 UTC on the 14th (23:00 local, on the 13th).
        foreach (var (at, tokens) in new[] { (Now.AddHours(-30), 1), (Now.AddHours(-1), 10), (Now.AddHours(-6), 100) })
        {
            await ledger.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, tokens, Timestamp: at), Ct);
        }

        InMemorySystemSettingsStore? settings = null;
        if (zone is not null)
        {
            settings = new InMemorySystemSettingsStore();
            await settings.UpsertAsync(LariSystemSettings.CreateDefault(Tenant) with { Presentation = TenantPresentationSettings.Create(null, null, zone) }, Ct);
        }

        var service = new BudgetService(budgets, ledger, usageCacheTtl: TimeSpan.Zero, clock: new FixedClock(Now), systemSettings: settings);
        return (await service.GetStatusesAsync(Tenant, Ct)).Single().CurrentUsage;
    }

    [Fact]
    public async Task WithoutATenantZoneTheDayIsTheSaoPauloDay()
        => Assert.Equal(110m, await UsedAsync(null));

    [Fact]
    public async Task WithATenantZoneTheDayIsTheLocalDay()
        => Assert.Equal(110m, await UsedAsync("America/Sao_Paulo"));
}
