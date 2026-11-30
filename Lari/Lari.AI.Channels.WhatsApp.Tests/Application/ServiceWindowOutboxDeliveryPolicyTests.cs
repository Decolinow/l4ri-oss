using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Domain;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

public sealed class ServiceWindowOutboxDeliveryPolicyTests
{
    private static readonly DateTimeOffset Now = TestFixtures.Now;

    private readonly ServiceWindowOutboxDeliveryPolicy _policy = new();

    [Fact]
    public void Decide_OpenWindow_Delivers()
    {
        var entry = TestFixtures.Entry(windowExpiresAt: Now.AddMinutes(1));

        Assert.Equal(ChannelOutboxDeliveryDecision.Deliver, _policy.Decide(entry, Now));
    }

    [Fact]
    public void Decide_ExpiredWindow_Holds()
    {
        var entry = TestFixtures.Entry(windowExpiresAt: Now.AddMinutes(-1));

        Assert.Equal(ChannelOutboxDeliveryDecision.Hold, _policy.Decide(entry, Now));
    }

    [Fact]
    public void Decide_WindowAtExactNow_Holds()
    {
        var entry = TestFixtures.Entry(windowExpiresAt: Now);

        Assert.Equal(ChannelOutboxDeliveryDecision.Hold, _policy.Decide(entry, Now));
    }

    [Fact]
    public void Decide_ExpiredWindow_WithTemplate_Delivers()
    {
        var entry = TestFixtures.Entry(windowExpiresAt: Now.AddMinutes(-1)) with
        {
            Message = new OutboundChannelMessage(
                Channel: "whatsapp",
                ChannelAccountId: "1234",
                ExternalConversationId: "15551234567",
                Text: string.Empty,
                TemplateName: "order_confirmation"),
        };

        Assert.Equal(ChannelOutboxDeliveryDecision.Deliver, _policy.Decide(entry, Now));
    }

    [Fact]
    public void Decide_OpenWindow_WithTemplate_Delivers()
    {
        var entry = TestFixtures.Entry(windowExpiresAt: Now.AddMinutes(1)) with
        {
            Message = new OutboundChannelMessage(
                Channel: "whatsapp",
                ChannelAccountId: "1234",
                ExternalConversationId: "15551234567",
                Text: string.Empty,
                TemplateName: "order_confirmation"),
        };

        Assert.Equal(ChannelOutboxDeliveryDecision.Deliver, _policy.Decide(entry, Now));
    }
}
