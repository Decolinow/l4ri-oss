using Lari.AI.Api.Hubs;
using Lari.AI.Core.Conversations.Domain;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Hubs;

/// <summary>
/// What the history route and the session channel show of a stored session that mixes every kind of message: the context blocks the model
/// saw (recalled memory, the media references of an upload) are never shown, while a published media-only message and typed messages are.
/// </summary>
public sealed class SessionHistoryTests
{
    private static ChatMessageRecord Message(ChatRole role, string? content, Dictionary<string, string>? metadata = null)
        => new(Guid.NewGuid(), Guid.NewGuid(), role, DateTimeOffset.UtcNow)
        {
            TenantId = "tenant-1",
            Content = content,
            Metadata = metadata ?? new()
        };

    [Fact]
    public void History_OfAMixedSession_ShowsPublishedMediaAndTypedMessagesButNoContextBlock()
    {
        var recalledMemory = Message(ChatRole.User, "Remembered: the user likes tea.",
            new() { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.RecalledMemory });
        var mediaContext = Message(ChatRole.User, "Attached media: [image m1]",
            new() { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.MediaContext });
        var published = Message(ChatRole.Assistant, null, new()
        {
            [ChatMessageKinds.MetadataKey] = ChatMessageKinds.Published,
            [ChatMessageKinds.CorrelationIdKey] = "job-1",
            [ChatMessageKinds.MediaPartsKey] = MediaPart.Serialize([new MediaPart("m1", MediaPartKind.Video, "video/mp4", 10, DateTimeOffset.UtcNow.AddDays(7))])
        });
        var typed = Message(ChatRole.User, "Hello");
        var reply = Message(ChatRole.Assistant, "Hi there");
        var emptyAssistant = Message(ChatRole.Assistant, "  ");

        var session = new[] { recalledMemory, mediaContext, typed, reply, published, emptyAssistant };

        var history = session.Where(SessionHistory.IsVisible).ToList();

        Assert.Equal([typed, reply, published], history);
        Assert.DoesNotContain(recalledMemory, history);
        Assert.DoesNotContain(mediaContext, history);

        // The session channel replays only the published ones, and the context blocks are never among them.
        Assert.Equal([published], session.Where(SessionHistory.IsPublished).ToList());
    }

    [Fact]
    public void ImageOnlyUserMessage_IsVisible_ButEmptyOrMalformedMediaIsHidden()
    {
        var parts = MediaPart.Serialize([new MediaPart("m1", MediaPartKind.Image, "image/png", 10, DateTimeOffset.UtcNow.AddDays(7))]);
        Assert.True(SessionHistory.IsVisible(Message(ChatRole.User, "", new() { [ChatMessageKinds.MediaPartsKey] = parts })));
        Assert.False(SessionHistory.IsVisible(Message(ChatRole.User, "", new() { [ChatMessageKinds.MediaPartsKey] = "[]" })));
        Assert.False(SessionHistory.IsVisible(Message(ChatRole.User, "", new() { [ChatMessageKinds.MediaPartsKey] = "bad" })));
    }
    [Fact]
    public void ContextBlock_IsHidden_EvenWhenItIsAnAssistantMessageWithMediaOrAContentPart()
    {
        var parts = MediaPart.Serialize([new MediaPart("m1", MediaPartKind.Image, "image/png", 10, DateTimeOffset.UtcNow.AddDays(7))]);
        var mediaBlockWithMedia = Message(ChatRole.Assistant, null, new()
        {
            [ChatMessageKinds.MetadataKey] = ChatMessageKinds.MediaContext,
            [ChatMessageKinds.MediaPartsKey] = parts
        });
        var memoryBlockWithMedia = Message(ChatRole.Assistant, "text", new()
        {
            [ChatMessageKinds.MetadataKey] = ChatMessageKinds.RecalledMemory,
            [ChatMessageKinds.MediaPartsKey] = parts
        });

        Assert.False(SessionHistory.IsVisible(mediaBlockWithMedia));
        Assert.False(SessionHistory.IsVisible(memoryBlockWithMedia));
    }
}
