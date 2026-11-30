using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Domain;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Domain;

public sealed class WhatsAppEventKeyTests
{
    [Fact]
    public void For_Message_UsesChannelAccountAndMessageId()
    {
        var channelEvent = new InboundChannelEvent(
            Channel: "whatsapp",
            ChannelAccountId: "1234",
            OccurredAt: DateTimeOffset.Parse("2026-08-01T10:00:00Z"),
            Message: TestFixtures.InboundMessage());

        Assert.Equal("whatsapp:inbound:1234:wamid.m1", WhatsAppEventKey.For(channelEvent));
    }

    [Fact]
    public void For_Message_SameMessageIdIsStableAcrossPayloads()
    {
        var first = new InboundChannelEvent(
            Channel: "whatsapp",
            ChannelAccountId: "1234",
            OccurredAt: DateTimeOffset.Parse("2026-08-01T10:00:00Z"),
            Message: TestFixtures.InboundMessage());
        var second = new InboundChannelEvent(
            Channel: "whatsapp",
            ChannelAccountId: "1234",
            OccurredAt: DateTimeOffset.Parse("2026-08-01T11:00:00Z"),
            Message: TestFixtures.InboundMessage());

        Assert.Equal(WhatsAppEventKey.For(first), WhatsAppEventKey.For(second));
    }

    [Fact]
    public void For_StatusUpdate_IncludesStatusAndTimestamp()
    {
        var update = new ChannelStatusUpdate(
            "wamid.out",
            ChannelMessageStatus.Delivered,
            DateTimeOffset.FromUnixTimeSeconds(1720000001));
        var channelEvent = new InboundChannelEvent(
            Channel: "whatsapp",
            ChannelAccountId: "1234",
            OccurredAt: update.OccurredAt,
            StatusUpdate: update);

        Assert.Equal("whatsapp:status:1234:wamid.out:Delivered:1720000001", WhatsAppEventKey.For(channelEvent));
    }

    [Fact]
    public void For_StatusUpdate_DifferentAccountsProduceDifferentKeys()
    {
        var update = new ChannelStatusUpdate(
            "wamid.out",
            ChannelMessageStatus.Delivered,
            DateTimeOffset.FromUnixTimeSeconds(1720000001));
        var first = new InboundChannelEvent(
            Channel: "whatsapp",
            ChannelAccountId: "1234",
            OccurredAt: update.OccurredAt,
            StatusUpdate: update);
        var second = new InboundChannelEvent(
            Channel: "whatsapp",
            ChannelAccountId: "5678",
            OccurredAt: update.OccurredAt,
            StatusUpdate: update);

        Assert.NotEqual(WhatsAppEventKey.For(first), WhatsAppEventKey.For(second));
    }
}
