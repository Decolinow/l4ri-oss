using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

public sealed class WhatsAppSpendGuardTests
{
    private static readonly DateTimeOffset Now = TestFixtures.Now;

    private sealed class Source : IWhatsAppSpendSettingsSource
    {
        public WhatsAppSpendSettings Settings { get; set; } = new()
        {
            MonthlyCap = 10m,
            Prices = new ChannelPriceTable("BRL", new Dictionary<string, decimal>
            {
                [ChannelPricingCategories.Service] = 1m,
                [ChannelPricingCategories.Utility] = 1m,
                [ChannelPricingCategories.Marketing] = 3m,
            }),
        };

        public ValueTask<WhatsAppSpendSettings> GetAsync(string tenantId, CancellationToken cancellationToken)
            => ValueTask.FromResult(Settings);
    }

    private sealed class Alert : IWhatsAppSpendAlert
    {
        public List<WhatsAppSpendSnapshot> Warnings { get; } = [];

        public Task WarnAsync(string tenantId, WhatsAppSpendSnapshot spend, CancellationToken cancellationToken)
        {
            Warnings.Add(spend);
            return Task.CompletedTask;
        }
    }

    private static ChannelOutboxEntry Entry(string? template = "lari_aviso", DateTimeOffset? windowExpiresAt = null)
    {
        var envelope = TestFixtures.Envelope(windowExpiresAt: windowExpiresAt ?? Now.AddHours(1));
        return new ChannelOutboxEntry(
            Guid.CreateVersion7(), envelope.TenantId, envelope.ConversationId, envelope.Channel,
            envelope.ChannelAccountId, envelope.RecipientId, null,
            envelope.Message with { TemplateName = template }, envelope.WindowExpiresAt,
            OutboxEntryStatus.Pending, null, 0, Now, null, null, null);
    }

    private static WhatsAppSpendGuard Guard(Source source, Alert? alert = null)
        => new(new MutableTimeProvider(Now), source, alert is null ? null : [alert]);

    [Fact]
    public async Task HundredTemplatesAgainstACapOfTen_HoldsFromTheEleventh_AndWarnsOnce()
    {
        var alert = new Alert();
        var guard = Guard(new Source(), alert);
        var reasons = new List<string?>();

        for (var i = 0; i < 100; i++)
        {
            reasons.Add(await guard.TryReserveAsync(Entry(), Now, CancellationToken.None));
        }

        Assert.All(reasons.Take(10), reason => Assert.Null(reason));
        Assert.All(reasons.Skip(10), reason => Assert.Equal(WhatsAppSpendGuard.CapReason, reason));
        Assert.Equal(8m, Assert.Single(alert.Warnings).Committed);
    }

    [Fact]
    public async Task PaidTemplateOutsideTheWindow_IsHeld()
    {
        var guard = Guard(new Source());

        var reason = await guard.TryReserveAsync(Entry(windowExpiresAt: Now), Now, CancellationToken.None);

        Assert.Equal(WhatsAppSpendGuard.WindowReason, reason);
        Assert.Equal(0m, (await guard.GetSpendAsync("tenant-1", CancellationToken.None)).Committed);
    }

    [Fact]
    public async Task FreeServiceMessages_CostNothing_ThenArePaid()
    {
        var source = new Source();
        source.Settings = source.Settings with { FreeServiceMessages = 1 };
        var guard = Guard(source);

        await guard.TryReserveAsync(Entry(template: null), Now, CancellationToken.None);
        await guard.TryReserveAsync(Entry(template: null), Now, CancellationToken.None);

        var spend = await guard.GetSpendAsync(Entry().TenantId, CancellationToken.None);
        Assert.Equal((1m, 2), (spend.Committed, spend.FreeServiceUsed));
    }

    [Fact]
    public async Task Meter_SettlesByTheReportedCategory_AndDropsFailures()
    {
        var guard = Guard(new Source());
        var delivered = Entry();
        var failed = Entry();
        await guard.TryReserveAsync(delivered, Now, CancellationToken.None);
        await guard.TryReserveAsync(failed, Now, CancellationToken.None);
        await guard.AcceptedAsync(delivered.Id, "wamid.1");
        await guard.AcceptedAsync(failed.Id, "wamid.2");

        await guard.SettleAsync("wamid.1", ChannelMessageStatus.Delivered, ChannelPricingCategories.Marketing, TestContext.Current.CancellationToken);
        await guard.SettleAsync("wamid.2", ChannelMessageStatus.Failed, cancellationToken: TestContext.Current.CancellationToken);

        var spend = await guard.GetSpendAsync(delivered.TenantId, CancellationToken.None);
        Assert.Equal((3m, 3m), (spend.Committed, spend.Spent));
    }

    [Fact]
    public async Task ARestartedGuardOnTheSameStore_KeepsTheSpend_AndDoesNotWarnAgain()
    {
        var store = new InMemoryWhatsAppSpendStore();
        var alert = new Alert();
        WhatsAppSpendGuard Start() => new(new MutableTimeProvider(Now), new Source(), [alert], store: store);
        var first = Start();
        for (var i = 0; i < 8; i++)
        {
            await first.TryReserveAsync(Entry(), Now, CancellationToken.None);
        }

        var restarted = Start();
        await restarted.TryReserveAsync(Entry(), Now, CancellationToken.None);

        Assert.Equal(9m, (await restarted.GetSpendAsync(Entry().TenantId, CancellationToken.None)).Committed);
        Assert.Single(alert.Warnings);
    }

    [Fact]
    public async Task SimulatedSpend_DoesNotAddToRealSpend()
    {
        var source = new Source();
        var real = source.Settings;
        var guard = Guard(source);
        source.Settings = real with { Simulated = true };
        await guard.TryReserveAsync(Entry(), Now, CancellationToken.None);

        source.Settings = real;

        Assert.Equal(0m, (await guard.GetSpendAsync(Entry().TenantId, CancellationToken.None)).Committed);
    }
}
