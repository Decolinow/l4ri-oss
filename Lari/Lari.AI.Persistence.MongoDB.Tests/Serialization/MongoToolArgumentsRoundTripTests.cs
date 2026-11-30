using System.Text.Json;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Persistence.MongoDB.Serialization;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Serialization;

public sealed class MongoToolArgumentsRoundTripTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"min\":1,\"max\":9}")]
    [InlineData("{\"query\":\"identifier \\\"q\\\" é\"}")]
    [InlineData("{\"a\":{\"b\":[1,2.5,true,null,\"x\"],\"c\":1.5},\"big\":12345678901234,\"d\":0.5}")]
    public void TheArgumentsOfAStoredToolCall_ReadBackAsTheJsonTheModelProduced(string json)
    {
        LariMongoSerialization.Configure();
        var arguments = JsonSerializer.Deserialize<IDictionary<string, object?>>(json);
        var record = new ChatMessageRecord(Guid.NewGuid(), Guid.NewGuid(), ChatRole.Assistant, DateTimeOffset.UtcNow)
        {
            AIContents = [new FunctionCallContent("call-1", "get_random_number", arguments)]
        };

        var stored = BsonSerializer.Deserialize<ChatMessageRecord>(record.ToBsonDocument());

        var replayed = Assert.IsType<FunctionCallContent>(stored.AIContents[0]).Arguments;
        // (A double such as 0.1 reads back with 17 digits; the provider client writes every number in one canonical form.)
        // A number must come back as a number, never as {"$numberInt":"1"}: the replayed call is part of every later request's prefix.
        Assert.Equal(JsonSerializer.Serialize(arguments), JsonSerializer.Serialize(replayed));
    }
}
