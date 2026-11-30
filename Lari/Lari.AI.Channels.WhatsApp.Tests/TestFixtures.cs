using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Domain;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Tests;

internal static class TestFixtures
{
    public static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-08-01T12:00:00Z");

    public static WhatsAppOptions Options(
        Guid? routerAgentId = null,
        string tenantId = "tenant-1",
        int maxOutboxAttempts = 5)
        => new()
        {
            TenantId = tenantId,
            RouterAgentId = routerAgentId,
            MaxOutboxAttempts = maxOutboxAttempts,
        };

    public static IOptions<WhatsAppOptions> OptionsWrapper(WhatsAppOptions options)
        => Microsoft.Extensions.Options.Options.Create(options);

    public static ChannelOutboxEntry Entry(
        Guid? id = null,
        OutboxEntryStatus status = OutboxEntryStatus.Pending,
        string? providerMessageId = null,
        int attempts = 0,
        DateTimeOffset? windowExpiresAt = null,
        DateTimeOffset? nextAttemptAt = null,
        DateTimeOffset? createdAt = null,
        string? lastError = null)
        => new(
            id ?? Guid.CreateVersion7(),
            "tenant-1",
            Guid.CreateVersion7(),
            "whatsapp",
            "1234",
            "15551234567",
            null,
            new OutboundChannelMessage("whatsapp", "1234", "15551234567", "Hello"),
            windowExpiresAt ?? Now.AddDays(1),
            status,
            providerMessageId,
            attempts,
            createdAt ?? Now,
            nextAttemptAt,
            null,
            lastError);

    public static ChannelOutboxEnvelope Envelope(
        DateTimeOffset? windowExpiresAt = null,
        string recipient = "15551234567")
        => new(
            TenantId: "tenant-1",
            ConversationId: Guid.CreateVersion7(),
            Channel: "whatsapp",
            ChannelAccountId: "1234",
            RecipientId: recipient,
            Message: new OutboundChannelMessage("whatsapp", "1234", recipient, "Hello"),
            WindowExpiresAt: windowExpiresAt ?? Now.AddDays(1));

    public static InboundChannelMessage InboundMessage(
        string externalConversationId = "15551234567",
        string externalMessageId = "wamid.m1",
        string text = "Hello",
        DateTimeOffset? occurredAt = null,
        string channelAccountId = "1234")
        => new(
            TenantId: string.Empty,
            Channel: "whatsapp",
            ChannelAccountId: channelAccountId,
            ExternalConversationId: externalConversationId,
            ExternalMessageId: externalMessageId,
            SenderId: externalConversationId,
            SenderName: null,
            Type: ChannelMessageType.Text,
            Text: text,
            OccurredAt: occurredAt ?? DateTimeOffset.Parse("2026-08-01T10:00:00Z"),
            ReplyToExternalMessageId: null,
            Attachments: [],
            Metadata: JsonDocument.Parse("{}"));
}
