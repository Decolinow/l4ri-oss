using System.Text;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Application;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

public sealed class WhatsAppInboundNormalizerTests
{
    private readonly WhatsAppInboundNormalizer _normalizer = new();

    [Fact]
    public async Task NormalizeAsync_TextMessage_ProducesInboundMessage()
    {
        var payload = """
        {
          "object": "whatsapp_business_account",
          "entry": [
            {
              "id": "WABA",
              "changes": [
                {
                  "field": "messages",
                  "value": {
                    "messaging_product": "whatsapp",
                    "metadata": { "display_phone_number": "16505551111", "phone_number_id": "1234" },
                    "contacts": [{ "profile": { "name": "Alice" }, "wa_id": "15551234567" }],
                    "messages": [
                      {
                        "from": "15551234567",
                        "id": "wamid.HBgN",
                        "timestamp": "1720000000",
                        "text": { "body": "Hello there" },
                        "type": "text"
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

        var events = await _normalizer.NormalizeAsync(
            Encoding.UTF8.GetBytes(payload),
            CancellationToken.None);

        var messageEvent = Assert.Single(events);
        Assert.True(messageEvent.IsMessage);

        var message = messageEvent.Message!;
        Assert.Equal("whatsapp", message.Channel);
        Assert.Equal("1234", message.ChannelAccountId);
        Assert.Equal("15551234567", message.ExternalConversationId);
        Assert.Equal("wamid.HBgN", message.ExternalMessageId);
        Assert.Equal("Alice", message.SenderName);
        Assert.Equal(ChannelMessageType.Text, message.Type);
        Assert.Equal("Hello there", message.Text);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1720000000), message.OccurredAt);
        Assert.Empty(message.Attachments);
        Assert.Equal(string.Empty, message.TenantId);
    }

    [Fact]
    public async Task NormalizeAsync_ImageWithMediaId_ProducesAttachment()
    {
        var payload = """
        {
          "entry": [
            {
              "changes": [
                {
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "messages": [
                      {
                        "from": "15551234567",
                        "id": "wamid.image",
                        "timestamp": "1720000000",
                        "type": "image",
                        "image": { "id": "media-42", "mime_type": "image/jpeg" }
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

        var events = await _normalizer.NormalizeAsync(
            Encoding.UTF8.GetBytes(payload),
            CancellationToken.None);

        var message = Assert.Single(events).Message!;
        Assert.Equal(ChannelMessageType.Image, message.Type);
        var attachment = Assert.Single(message.Attachments);
        Assert.Equal("media-42", attachment.Id);
        Assert.Equal(ChannelMessageType.Image, attachment.Type);
    }

    [Fact]
    public async Task NormalizeAsync_StatusUpdate_ProducesStatusEvent()
    {
        var payload = """
        {
          "entry": [
            {
              "changes": [
                {
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "statuses": [
                      {
                        "id": "wamid.out",
                        "status": "read",
                        "timestamp": "1720000001",
                        "errors": [{ "code": 131047, "title": "Re-engagement message" }]
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

        var events = await _normalizer.NormalizeAsync(
            Encoding.UTF8.GetBytes(payload),
            CancellationToken.None);

        var statusEvent = Assert.Single(events);
        Assert.True(statusEvent.IsStatusUpdate);
        Assert.Equal("wamid.out", statusEvent.StatusUpdate!.ExternalMessageId);
        Assert.Equal(ChannelMessageStatus.Read, statusEvent.StatusUpdate.Status);
        Assert.Equal("Re-engagement message", statusEvent.StatusUpdate.ErrorDescription);
    }

    [Fact]
    public async Task NormalizeAsync_UnknownMessageType_DoesNotThrow()
    {
        var payload = """
        {
          "entry": [
            {
              "changes": [
                {
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "messages": [
                      {
                        "from": "15551234567",
                        "id": "wamid.unknown",
                        "timestamp": "1720000000",
                        "type": "foobar"
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

        var events = await _normalizer.NormalizeAsync(
            Encoding.UTF8.GetBytes(payload),
            CancellationToken.None);

        var message = Assert.Single(events).Message!;
        Assert.Equal(ChannelMessageType.Unknown, message.Type);
        Assert.Equal(JsonValueKind.Object, message.Metadata.RootElement.ValueKind);
    }

    [Fact]
    public async Task NormalizeAsync_MissingEntry_ReturnsEmpty()
    {
        var events = await _normalizer.NormalizeAsync(
            Encoding.UTF8.GetBytes("""{"object":"other"}"""),
            CancellationToken.None);

        Assert.Empty(events);
    }

    [Fact]
    public async Task NormalizeAsync_MixedMessagesAndStatuses_ProducesBoth()
    {
        var payload = """
        {
          "entry": [
            {
              "changes": [
                {
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "messages": [
                      { "from": "15551234567", "id": "wamid.a", "timestamp": "1720000000", "type": "text", "text": { "body": "hi" } }
                    ],
                    "statuses": [
                      { "id": "wamid.b", "status": "delivered", "timestamp": "1720000001" }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

        var events = await _normalizer.NormalizeAsync(
            Encoding.UTF8.GetBytes(payload),
            CancellationToken.None);

        Assert.Equal(2, events.Count);
        Assert.Equal(1, events.Count(e => e.IsMessage));
        Assert.Equal(1, events.Count(e => e.IsStatusUpdate));
    }

    [Theory]
    [InlineData("audio", """{ "id": "m1", "mime_type": "audio/ogg" }""", ChannelMessageType.Audio, 1)]
    [InlineData("image", """{ "id": "m2", "mime_type": "image/jpeg" }""", ChannelMessageType.Image, 1)]
    [InlineData("document", """{ "id": "m3", "mime_type": "application/pdf" }""", ChannelMessageType.Document, 1)]
    [InlineData("video", """{ "id": "m4", "mime_type": "video/mp4" }""", ChannelMessageType.Video, 1)]
    [InlineData("sticker", """{ "id": "m5", "mime_type": "image/webp" }""", ChannelMessageType.Sticker, 1)]
    [InlineData("location", """{ "latitude": -23.5, "longitude": -46.6 }""", ChannelMessageType.Location, 0)]
    [InlineData("reaction", """{ "emoji": "thumbs_up" }""", ChannelMessageType.Reaction, 0)]
    [InlineData("interactive", """{ "type": "button_reply" }""", ChannelMessageType.Interactive, 0)]
    [InlineData("button", """{ "text": "Yes" }""", ChannelMessageType.Button, 0)]
    public async Task NormalizeAsync_MediaMessage_ProducesTypeAndAttachments(
        string messageType,
        string mediaJson,
        ChannelMessageType expectedType,
        int expectedAttachmentCount)
    {
        var payload = $$"""
        {
          "entry": [
            {
              "changes": [
                {
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "messages": [
                      {
                        "from": "15551234567",
                        "id": "wamid.media",
                        "timestamp": "1720000000",
                        "type": "{{messageType}}",
                        "{{messageType}}": {{mediaJson}}
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

        var message = Assert.Single(
            await _normalizer.NormalizeAsync(Encoding.UTF8.GetBytes(payload), CancellationToken.None)).Message!;

        Assert.Equal(expectedType, message.Type);
        if (expectedAttachmentCount == 0)
        {
            Assert.Empty(message.Attachments);
        }
        else
        {
            Assert.Single(message.Attachments);
        }
    }

    [Fact]
    public async Task NormalizeAsync_MultipleMessagesInSameEnvelope_ProducesAllMessages()
    {
        var payload = """
        {
          "entry": [
            {
              "changes": [
                {
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "messages": [
                      { "from": "15551234567", "id": "wamid.a", "timestamp": "1720000000", "type": "text", "text": { "body": "first" } },
                      { "from": "15551234567", "id": "wamid.b", "timestamp": "1720000001", "type": "text", "text": { "body": "second" } },
                      { "from": "15551234567", "id": "wamid.c", "timestamp": "1720000002", "type": "text", "text": { "body": "third" } }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

        var events = await _normalizer.NormalizeAsync(
            Encoding.UTF8.GetBytes(payload),
            CancellationToken.None);

        Assert.Equal(3, events.Count(e => e.IsMessage));
        Assert.Equal(
            new[] { "wamid.a", "wamid.b", "wamid.c" },
            events.Select(e => e.Message!.ExternalMessageId));
    }

    [Fact]
    public async Task NormalizeAsync_ReplyContext_ProducesReplyToExternalMessageId()
    {
        var payload = """
        {
          "entry": [
            {
              "changes": [
                {
                  "value": {
                    "metadata": { "phone_number_id": "1234" },
                    "messages": [
                      {
                        "from": "15551234567",
                        "id": "wamid.reply",
                        "timestamp": "1720000000",
                        "type": "text",
                        "context": { "id": "wamid.prev" },
                        "text": { "body": "thanks" }
                      }
                    ]
                  }
                }
              ]
            }
          ]
        }
        """;

        var message = Assert.Single(
            await _normalizer.NormalizeAsync(Encoding.UTF8.GetBytes(payload), CancellationToken.None)).Message!;

        Assert.Equal("wamid.prev", message.ReplyToExternalMessageId);
    }
}
