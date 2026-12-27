using System.Text.Json;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.ChannelApprovals;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Channels.Tests;

public sealed class ChannelLinkVerificationServiceTests
{
    private const string Number = "5511999994321";

    [Fact]
    public async Task AnAdminRegisteredNumber_IsActiveAtOnce_Audited_AndNotDuplicated()
    {
        var harness = new Harness();
        var token = TestContext.Current.CancellationToken;

        var link = await harness.AuthorizeAsync();

        Assert.Equal(ChannelSenderLinkState.Active, (await harness.LinkAsync()).State);
        Assert.Null(link.ConfirmedAt);
        Assert.Null(await harness.Service.CreateCodeAsync("tenant-1", link.Id, "user-1", token));
        Assert.Null(await harness.Service.AuthorizeAsync("tenant-1", "whatsapp", "account", Number, "user-2", "admin-1", token));
        var entries = await harness.Audit.ListAsync("tenant-1", null, 10, token);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.ChannelSenderLinked);
        Assert.DoesNotContain(entries, entry => entry.Detail!.Contains(Number));
        Assert.Equal(ChannelLinkOutcome.Left, (await harness.SendAsync(Number, "PARAR", "in-1")).Outcome);
    }

    [Fact]
    public async Task TheRightCodeFromTheRightNumber_Confirms_OnceAndWithConsent()
    {
        var harness = new Harness();
        var link = await harness.PendingAsync();
        Assert.Equal(ChannelSenderLinkState.AwaitingConfirmation, link.State);
        var code = await harness.CodeAsync(link);
        Assert.StartsWith("https://wa.me/5511000000000?text=VINCULAR%20", code.OpenChatUrl);

        var result = await harness.SendAsync(Number, code.Message, "in-1");

        Assert.Equal(ChannelLinkOutcome.Confirmed, result.Outcome);
        var stored = await harness.LinkAsync();
        Assert.Equal((ChannelSenderLinkState.Active, "bsuid-1"), (stored.State, stored.BusinessScopedUserId));
        Assert.NotNull(stored.ConsentText);
        Assert.Equal(ChannelLinkOutcome.Ignored, (await harness.SendAsync(Number, code.Message, "in-1")).Outcome);
        Assert.Equal(ChannelLinkOutcome.Refused, (await harness.SendAsync(Number, code.Message, "in-2")).Outcome);
    }

    [Fact]
    public async Task TheRightCodeFromAnotherNumber_IsSilentAndAuditedMasked()
    {
        var harness = new Harness();
        var code = await harness.CodeAsync(await harness.PendingAsync());

        var result = await harness.SendAsync("5521888887777", code.Message, "in-1");

        Assert.Equal(new ChannelLinkResult(ChannelLinkOutcome.NotHandled), result);
        Assert.Equal(ChannelSenderLinkState.AwaitingConfirmation, (await harness.LinkAsync()).State);
        var entries = await harness.Audit.ListAsync("tenant-1", null, 10, TestContext.Current.CancellationToken);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.ChannelSenderRefused);
        Assert.DoesNotContain(entries, entry => entry.Detail!.Contains(Number) || entry.Detail.Contains(code.Code));
    }

    [Theory]
    [InlineData(11, 0)]
    [InlineData(0, 5)]
    public async Task AnExpiredOrGuessedCode_IsRefused(int minutesLater, int wrongFirst)
    {
        var harness = new Harness();
        var code = await harness.CodeAsync(await harness.PendingAsync());
        var wrong = code.Code == "000000" ? "000001" : "000000";
        for (var index = 0; index < wrongFirst; index++)
        {
            await harness.SendAsync(Number, $"VINCULAR {wrong}", $"wrong-{index}");
        }

        harness.Clock.Now = harness.Clock.Now.AddMinutes(minutesLater);

        Assert.Equal(ChannelLinkOutcome.Refused, (await harness.SendAsync(Number, code.Message, "in-1")).Outcome);
        Assert.Equal(ChannelSenderLinkState.AwaitingConfirmation, (await harness.LinkAsync()).State);
    }

    [Fact]
    public async Task Stop_Revokes_AndConfirms()
    {
        var harness = new Harness();
        await harness.AuthorizeAsync();

        var result = await harness.SendAsync(Number, " parar ", "in-1");

        Assert.Equal(ChannelLinkOutcome.Left, result.Outcome);
        Assert.NotNull(result.Reply);
        Assert.Equal(ChannelSenderLinkState.Revoked, (await harness.LinkAsync()).State);
    }

    [Fact]
    public async Task AnUnusedLink_IsWarnedAndThenRevoked()
    {
        var harness = new Harness();
        var code = await harness.CodeAsync(await harness.PendingAsync());
        await harness.SendAsync(Number, code.Message, "in-1");
        var start = harness.Clock.Now;

        harness.Clock.Now = start.AddDays(83);
        await harness.Service.SweepInactiveAsync(TestContext.Current.CancellationToken);
        Assert.NotNull((await harness.LinkAsync()).InactivityWarnedAt);
        harness.Clock.Now = start.AddDays(90);
        await harness.Service.SweepInactiveAsync(TestContext.Current.CancellationToken);

        Assert.True((await harness.LinkAsync()).Revoked);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Access : IEffectiveAccessResolver
    {
        public ValueTask<EffectiveAccess?> ResolveAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<EffectiveAccess?>(new EffectiveAccess(userId, tenantId, "u@example.test", "U", "u", [], [], [], []));
    }

    private sealed class Harness
    {
        public Harness()
            => Service = new ChannelLinkVerificationService(
                new ChannelLinkOptions { BusinessPhoneNumber = "+55 11 0000-00000" }, Links, new Access(), Audit, clock: Clock);

        public Clock Clock { get; } = new();
        public InMemoryChannelSenderLinkStore Links { get; } = new();
        public InMemorySecurityAuditStore Audit { get; } = new();
        public ChannelLinkVerificationService Service { get; }

        public async Task<ChannelSenderLink> AuthorizeAsync()
            => (await Service.AuthorizeAsync("tenant-1", "whatsapp", "account", "+55 11 99999-4321", "user-1", "admin-1",
                TestContext.Current.CancellationToken))!;

        // A link still awaiting confirmation, as earlier versions left it.
        public async Task<ChannelSenderLink> PendingAsync()
        {
            var link = await AuthorizeAsync();
            Assert.True(await Links.TryUpdateAsync(
                link with { State = ChannelSenderLinkState.AwaitingConfirmation }, TestContext.Current.CancellationToken));
            return await LinkAsync();
        }

        public async Task<ChannelLinkCode> CodeAsync(ChannelSenderLink link)
            => (await Service.CreateCodeAsync("tenant-1", link.Id, "user-1", TestContext.Current.CancellationToken))!;

        public async Task<ChannelSenderLink> LinkAsync()
            => Assert.Single(await Links.ListAsync("tenant-1", TestContext.Current.CancellationToken));

        public Task<ChannelLinkResult> SendAsync(string sender, string text, string id)
            => Service.TryHandleAsync(
                new InboundChannelMessage("tenant-1", "whatsapp", "account", sender, id, sender, null, ChannelMessageType.Text, text,
                    Clock.Now, null, [], JsonDocument.Parse("{}")),
                "bsuid-1", TestContext.Current.CancellationToken);
    }
}
