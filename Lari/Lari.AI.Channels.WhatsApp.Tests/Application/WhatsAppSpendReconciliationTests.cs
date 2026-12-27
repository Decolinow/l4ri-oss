using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Runtime.Billing.Application;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

public sealed class WhatsAppSpendReconciliationTests
{
    private static readonly DateTimeOffset Now = TestFixtures.Now;

    [Fact]
    public async Task ThePeriodShowsTheSameValueAsTheChannelScreen_WithoutSimulatedOrOtherTenants()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new InMemoryWhatsAppSpendStore();
        await store.SaveAsync(Charge(0.30m, delivered: true), token);
        await store.SaveAsync(Charge(0.05m), token);
        await store.SaveAsync(Charge(9m, simulated: true), token);
        await store.SaveAsync(Charge(7m, tenant: "other"), token);
        await store.SaveAsync(Charge(5m, month: Now.AddMonths(-2)), token);
        var screen = await new WhatsAppSpendGuard(new MutableTimeProvider(Now), store: store).GetSpendAsync("tenant-a", token);

        var report = await Service(store).GetReportAsync("tenant-a", Now.AddDays(-1), Now, token);

        var brl = Assert.Single(report.Currencies);
        Assert.Equal(("BRL", screen.Committed, screen.Committed), (brl.Currency, brl.WhatsApp, brl.Total));
        Assert.Equal(0.35m, brl.WhatsApp);
    }

    [Fact]
    public async Task EveryMonthTheWindowTouchesCounts()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new InMemoryWhatsAppSpendStore();
        await store.SaveAsync(Charge(1m), token);
        await store.SaveAsync(Charge(5m, month: Now.AddMonths(-2)), token);

        var report = await Service(store).GetReportAsync("tenant-a", Now.AddMonths(-2), Now, token);

        Assert.Equal(6m, Assert.Single(report.Currencies).WhatsApp);
    }

    [Fact]
    public async Task WithoutTheChannelOrPaidMessagesThereIsNoLine()
    {
        var token = TestContext.Current.CancellationToken;
        var free = new InMemoryWhatsAppSpendStore();
        await free.SaveAsync(Charge(0m), token);

        Assert.Empty((await Service(null).GetReportAsync("tenant-a", Now.AddDays(-1), Now, token)).Currencies);
        Assert.Empty((await Service(free).GetReportAsync("tenant-a", Now.AddDays(-1), Now, token)).Currencies);
    }

    private static UsageReconciliationService Service(IWhatsAppSpendStore? store) => new(whatsApp: store);

    private static WhatsAppSpendCharge Charge(
        decimal cost, bool delivered = false, bool simulated = false, string tenant = "tenant-a", DateTimeOffset? month = null)
        => new()
        {
            EntryId = Guid.NewGuid(),
            TenantId = tenant,
            Month = (month ?? Now).UtcDateTime.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
            Simulated = simulated,
            Account = "account",
            Category = "utility",
            Cost = cost,
            Delivered = delivered,
        };
}
