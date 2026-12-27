using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Persistence.MongoDB.Serialization;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Serialization;

public sealed class MongoChatSerializationTests
{
    [Fact]
    public void ChatMessageRecord_IsStoredUnderItsIdAsTheDocumentKey_SoAnInsertWithTheSameIdCannotDuplicate()
    {
        // MongoChatStore.AddIfAbsentAsync relies on this: a published message has an id derived from (session, correlation id), and the
        // unique _id turns a second insert into a duplicate-key error that the store reads as "already there".
        LariMongoSerialization.Configure();
        var id = Guid.CreateVersion7();
        var message = new ChatMessageRecord(id, Guid.CreateVersion7(), ChatRole.Assistant, DateTimeOffset.UtcNow)
        {
            TenantId = "tenant-a",
            Content = "Your video is ready.",
            Metadata = new()
            {
                [ChatMessageKinds.MetadataKey] = ChatMessageKinds.Published,
                [ChatMessageKinds.CorrelationIdKey] = "job-1",
                [ChatMessageKinds.MediaPartsKey] = "[{\"mediaId\":\"m1\"}]"
            },
            Sequence = 7
        };

        var document = message.ToBsonDocument();
        var roundTripped = BsonSerializer.Deserialize<ChatMessageRecord>(document);

        Assert.True(document.Contains("_id"));
        Assert.False(document.Contains("Id"));
        Assert.Equal(id, document["_id"].AsGuid);
        Assert.Equal("job-1", roundTripped.Metadata[ChatMessageKinds.CorrelationIdKey]);
        Assert.Equal("[{\"mediaId\":\"m1\"}]", roundTripped.Metadata[ChatMessageKinds.MediaPartsKey]);
        Assert.Equal(7, roundTripped.Sequence);
    }

    [Fact]
    public void ChatMessageRecord_WithToolContent_RoundTripsThroughBson()
    {
        LariMongoSerialization.Configure();
        var message = new ChatMessageRecord(
            Guid.CreateVersion7(),
            Guid.CreateVersion7(),
            ChatRole.Assistant,
            DateTimeOffset.UtcNow)
        {
            AIContents =
            [
                new TextContent("Checking the current time."),
                new TextReasoningContent("I should use the time tool.")
                {
                    ProtectedData = "provider-private-reasoning-data",
                    AdditionalProperties = new() { ["lari.reasoning.signed_prefix"] = "abc" }
                },
                new FunctionCallContent(
                    "call-1",
                    "get_current_datetime",
                    new Dictionary<string, object?>()),
                new FunctionResultContent("call-1", "Current local time: 11:05")
            ]
        };

        var document = message.ToBsonDocument();
        var roundTripped = BsonSerializer.Deserialize<ChatMessageRecord>(document);
        var persistedJson = document.ToJson();

        Assert.DoesNotContain("Lari.AI.", persistedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Version=", persistedJson, StringComparison.Ordinal);
        Assert.Equal(
            "Checking the current time.",
            Assert.IsType<TextContent>(roundTripped.AIContents[0]).Text);
        var reasoning = Assert.IsType<TextReasoningContent>(roundTripped.AIContents[1]);
        Assert.Equal("I should use the time tool.", reasoning.Text);
        Assert.Equal("provider-private-reasoning-data", reasoning.ProtectedData);
        Assert.Equal("abc", reasoning.AdditionalProperties?["lari.reasoning.signed_prefix"]?.ToString());
        var toolCall = Assert.IsType<FunctionCallContent>(roundTripped.AIContents[2]);
        Assert.Equal("call-1", toolCall.CallId);
        Assert.Equal("get_current_datetime", toolCall.Name);
        var toolResult = Assert.IsType<FunctionResultContent>(
            roundTripped.AIContents[3]);
        Assert.Equal("call-1", toolResult.CallId);
        Assert.Equal("Current local time: 11:05", toolResult.Result);
    }
}
