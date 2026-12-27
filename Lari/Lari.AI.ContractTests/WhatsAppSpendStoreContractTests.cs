using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Core.ChannelSettings;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>What every <see cref="IWhatsAppSpendStore"/> must do.</summary>
public abstract class WhatsAppSpendStoreContractTests : IAsyncLifetime
{
    private IWhatsAppSpendStore? _store;

    protected abstract Task<IWhatsAppSpendStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private IWhatsAppSpendStore Store
    {
        get
        {
            Assert.SkipWhen(_store is null, "The store's server is not available.");
            return _store!;
        }
    }

    private static WhatsAppSpendCharge Charge(string tenant = "a", string month = "2026-12", bool simulated = false)
        => new()
        {
            EntryId = Guid.CreateVersion7(),
            TenantId = tenant,
            Month = month,
            Simulated = simulated,
            Account = "111",
            Category = "utility",
            Cost = 0.0436m,
        };

    [Fact]
    public async Task ListsOnlyTheTenantMonthAndKind()
    {
        var token = TestContext.Current.CancellationToken;
        var mine = Charge();
        foreach (var charge in new[] { mine, Charge(tenant: "b"), Charge(month: "2026-11"), Charge(simulated: true) })
        {
            await Store.SaveAsync(charge, token);
        }

        Assert.Equal(mine, Assert.Single(await Store.ListAsync("a", "2026-12", false, token)));
    }

    [Fact]
    public async Task SaveReplaces_AndRemoveDrops()
    {
        var token = TestContext.Current.CancellationToken;
        var charge = Charge();
        await Store.SaveAsync(charge, token);
        var accepted = charge with { ProviderMessageId = "wamid.1", Delivered = true };

        await Store.SaveAsync(accepted, token);

        Assert.Equal(accepted, await Store.GetAsync(charge.EntryId, token));
        Assert.Equal(accepted, await Store.FindByProviderMessageIdAsync("wamid.1", token));
        await Store.RemoveAsync(charge.EntryId, token);
        Assert.Null(await Store.GetAsync(charge.EntryId, token));
        Assert.Null(await Store.FindByProviderMessageIdAsync("wamid.1", token));
    }

    private static WhatsAppSpendRequest Request(
        WhatsAppSpendCharge charge, int free = 0, bool paidAllowed = true, decimal cap = 10m)
        => new() { Charge = charge, MonthlyCap = cap, FreeAllowance = free, PaidAllowed = paidAllowed };

    [Fact]
    public async Task ReserveWritesUpToTheCap_AndReplacesOrDropsTheEntrysCharge()
    {
        var token = TestContext.Current.CancellationToken;
        var first = Charge() with { Cost = 6m };
        var second = Charge() with { Cost = 6m };

        Assert.Equal(WhatsAppSpendHold.None, (await Store.ReserveAsync(Request(first), token)).Hold);
        Assert.Equal(WhatsAppSpendHold.None, (await Store.ReserveAsync(Request(first), token)).Hold);
        Assert.Equal(WhatsAppSpendHold.Cap, (await Store.ReserveAsync(Request(second), token)).Hold);
        Assert.Equal(first, Assert.Single(await Store.ListAsync("a", "2026-12", false, token)));

        var held = await Store.ReserveAsync(Request(first, paidAllowed: false), token);

        Assert.Equal(WhatsAppSpendHold.PaidNotAllowed, held.Hold);
        Assert.Empty(await Store.ListAsync("a", "2026-12", false, token));
    }

    [Fact]
    public async Task ParallelReservations_NeverPassTheCapOrTheFreeAllowance()
    {
        var token = TestContext.Current.CancellationToken;
        var store = Store;

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(
            async () => await store.ReserveAsync(Request(Charge() with { Cost = 1m }, free: 3), token), token)));

        Assert.Equal(13, results.Count(r => r.Hold == WhatsAppSpendHold.None));
        var charges = await store.ListAsync("a", "2026-12", false, token);
        Assert.Equal((13, 10m), (charges.Count, charges.Sum(c => c.Cost)));
    }

    [Fact]
    public async Task TwoGuardsOnTheSameStore_NeverPassTheCap()
    {
        var token = TestContext.Current.CancellationToken;
        var store = Store;
        var now = TimeProvider.System.GetUtcNow();
        var settings = new Settings();
        WhatsAppSpendGuard[] guards =
            [new(TimeProvider.System, settings, store: store), new(TimeProvider.System, settings, store: store)];

        var reasons = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(
            () => guards[i % 2].TryReserveAsync(Entry(now), now, token), token)));

        Assert.Equal(10, reasons.Count(reason => reason is null));
        Assert.All(reasons.Where(reason => reason is not null), r => Assert.Equal(WhatsAppSpendGuard.CapReason, r));
        Assert.Equal(10m, (await guards[0].GetSpendAsync("a", token)).Committed);
    }

    private sealed class Settings : IWhatsAppSpendSettingsSource
    {
        public ValueTask<WhatsAppSpendSettings> GetAsync(string tenantId, CancellationToken cancellationToken)
            => ValueTask.FromResult(new WhatsAppSpendSettings
            {
                MonthlyCap = 10m,
                Prices = new ChannelPriceTable(
                    "BRL", new Dictionary<string, decimal> { [ChannelPricingCategories.Utility] = 1m }),
            });
    }

    private static ChannelOutboxEntry Entry(DateTimeOffset now)
        => new(
            Guid.CreateVersion7(), "a", Guid.CreateVersion7(), "whatsapp", "111", "TESTE", null,
            new OutboundChannelMessage("whatsapp", "111", "TESTE", "TESTE", TemplateName: "lari_aviso"),
            now.AddHours(1), OutboxEntryStatus.Pending, null, 0, now, null, null, null);

    [Fact]
    public async Task WarnsOncePerTenantMonthAndKind()
    {
        var token = TestContext.Current.CancellationToken;

        Assert.True(await Store.TryMarkWarnedAsync("a", "2026-12", false, token));
        Assert.False(await Store.TryMarkWarnedAsync("a", "2026-12", false, token));
        Assert.True(await Store.TryMarkWarnedAsync("a", "2026-12", true, token));
        Assert.True(await Store.TryMarkWarnedAsync("a", "2027-01", false, token));
        Assert.True(await Store.TryMarkWarnedAsync("b", "2026-12", false, token));
    }
}
