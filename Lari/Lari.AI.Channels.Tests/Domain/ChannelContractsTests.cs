using Lari.AI.Channels.Domain;
using Xunit;

namespace Lari.AI.Channels.Tests.Domain;

public sealed class ChannelConversationTests
{
    private static ChannelConversation CreateConversation(
        DateTimeOffset? lastCustomerMessageAt,
        DateTimeOffset? windowExpiresAt)
        => new(
            Id: Guid.NewGuid(),
            TenantId: "tenant-1",
            Channel: "whatsapp",
            ChannelAccountId: "phone-1",
            ExternalConversationId: "wa-1",
            AgentSessionId: Guid.NewGuid(),
            Mode: ChannelConversationMode.Bot,
            LastCustomerMessageAt: lastCustomerMessageAt,
            CustomerServiceWindowExpiresAt: windowExpiresAt);

    [Fact]
    public void IsServiceWindowOpen_TrueWhenExpiryIsInTheFuture()
    {
        var conversation = CreateConversation(
            lastCustomerMessageAt: DateTimeOffset.UtcNow,
            windowExpiresAt: DateTimeOffset.UtcNow.AddHours(1));

        Assert.True(conversation.IsServiceWindowOpen);
    }

    [Fact]
    public void IsServiceWindowOpen_FalseWhenWindowExpired()
    {
        var conversation = CreateConversation(
            lastCustomerMessageAt: DateTimeOffset.UtcNow.AddHours(-25),
            windowExpiresAt: DateTimeOffset.UtcNow.AddHours(-1));

        Assert.False(conversation.IsServiceWindowOpen);
    }

    [Fact]
    public void IsServiceWindowOpen_FalseWhenNoCustomerMessage()
    {
        var conversation = CreateConversation(
            lastCustomerMessageAt: null,
            windowExpiresAt: null);

        Assert.False(conversation.IsServiceWindowOpen);
    }
}

public sealed class InboundChannelEventTests
{
    private static InboundChannelMessage CreateMessage() => new(
        TenantId: "tenant-1",
        Channel: "whatsapp",
        ChannelAccountId: "phone-1",
        ExternalConversationId: "wa-1",
        ExternalMessageId: "wamid-1",
        SenderId: "wa-id-1",
        SenderName: "Alice",
        Type: ChannelMessageType.Text,
        Text: "Hello",
        OccurredAt: DateTimeOffset.UtcNow,
        ReplyToExternalMessageId: null,
        Attachments: [],
        Metadata: System.Text.Json.JsonDocument.Parse("{}"));

    [Fact]
    public void IsMessage_TrueOnlyForMessageEvents()
    {
        var messageEvent = new InboundChannelEvent(
            Channel: "whatsapp",
            ChannelAccountId: "phone-1",
            OccurredAt: DateTimeOffset.UtcNow,
            Message: CreateMessage());

        var statusEvent = new InboundChannelEvent(
            Channel: "whatsapp",
            ChannelAccountId: "phone-1",
            OccurredAt: DateTimeOffset.UtcNow,
            StatusUpdate: new ChannelStatusUpdate(
                "wamid-1",
                ChannelMessageStatus.Read,
                DateTimeOffset.UtcNow));

        Assert.True(messageEvent.IsMessage);
        Assert.False(messageEvent.IsStatusUpdate);
        Assert.False(statusEvent.IsMessage);
        Assert.True(statusEvent.IsStatusUpdate);
    }
}

public sealed class OutboundSendResultTests
{
    [Fact]
    public void Success_CarriesExternalMessageId()
    {
        var result = OutboundSendResult.Success("wamid-out-1");

        Assert.True(result.IsSuccess);
        Assert.Equal("wamid-out-1", result.ExternalMessageId);
    }

    [Fact]
    public void Failure_CarriesErrorCodeAndDescription()
    {
        var result = OutboundSendResult.Failure("131047", "Message undeliverable");

        Assert.False(result.IsSuccess);
        Assert.Equal("131047", result.ErrorCode);
        Assert.Equal("Message undeliverable", result.ErrorDescription);
    }
}
