using Lari.AI.Core.Memory.Domain;
using Lari.AI.Persistence.MongoDB.Memory;
using System.Net;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>The language of the memory text index and when the migration has to rebuild it (the index itself needs a server).</summary>
public sealed class MongoMemoryTextIndexTests
{
    private static MongoCommandException Refusal(int code, string codeName)
        => new(
            new ConnectionId(new ServerId(new ClusterId(1), new DnsEndPoint("localhost", 27017))),
            "refused",
            new BsonDocument(),
            new BsonDocument { { "code", code }, { "codeName", codeName } });

    [Theory]
    [InlineData(85, "IndexOptionsConflict")]
    [InlineData(86, "IndexKeySpecsConflict")]
    [InlineData(68, "IndexAlreadyExists")]
    [InlineData(276, "IndexBuildAborted")]
    [InlineData(117, "ConflictingOperationInProgress")]
    public void ARefusalCausedByAnotherReplicasIndexWork_IsRecognisedAsConcurrent(int code, string codeName)
        => Assert.True(MongoMemoryTextIndex.IsConcurrentIndexConflict(Refusal(code, codeName)));

    [Theory]
    [InlineData(13, "Unauthorized")]
    [InlineData(2, "BadValue")]
    public void AnotherRefusal_IsNotRetried(int code, string codeName)
        => Assert.False(MongoMemoryTextIndex.IsConcurrentIndexConflict(Refusal(code, codeName)));

    private static BsonDocument TextIndex(string? defaultLanguage)
    {
        var index = new BsonDocument
        {
            ["name"] = "TenantId_1_UserId_1_Content_text",
            ["key"] = new BsonDocument { ["TenantId"] = 1, ["UserId"] = 1, ["_fts"] = "text", ["_ftsx"] = 1 }
        };
        if (defaultLanguage is not null)
        {
            index["default_language"] = defaultLanguage;
        }

        return index;
    }

    [Theory]
    [InlineData(MemoryFullTextLanguage.Simple, "none")]
    [InlineData(MemoryFullTextLanguage.English, "english")]
    [InlineData(MemoryFullTextLanguage.Portuguese, "portuguese")]
    public void Language_IsTheMongoLanguageOfTheSetting(MemoryFullTextLanguage language, string expected)
        => Assert.Equal(expected, MongoMemoryTextIndex.Language(language));

    [Fact]
    public void FindTextIndex_ReturnsTheIndexWithTheTextKey()
    {
        var owner = new BsonDocument { ["name"] = "_id_", ["key"] = new BsonDocument { ["_id"] = 1 } };

        var found = MongoMemoryTextIndex.FindTextIndex([owner, TextIndex("english")]);

        Assert.Equal("TenantId_1_UserId_1_Content_text", found!["name"].AsString);
        Assert.Null(MongoMemoryTextIndex.FindTextIndex([owner]));
    }

    [Fact]
    public void NeedsRebuild_WhenTheIndexWasBuiltForAnotherLanguage()
    {
        Assert.True(MongoMemoryTextIndex.NeedsRebuild(TextIndex("english"), MemoryFullTextLanguage.Portuguese));
        Assert.True(MongoMemoryTextIndex.NeedsRebuild(TextIndex("portuguese"), MemoryFullTextLanguage.Simple));
        // An index without default_language has the server default, english.
        Assert.True(MongoMemoryTextIndex.NeedsRebuild(TextIndex(null), MemoryFullTextLanguage.Simple));
        Assert.True(MongoMemoryTextIndex.NeedsRebuild(TextIndex(null), MemoryFullTextLanguage.Portuguese));
    }

    [Fact]
    public void NeedsRebuild_IsFalse_ForTheSameLanguage_AndForNoIndex()
    {
        Assert.False(MongoMemoryTextIndex.NeedsRebuild(TextIndex("portuguese"), MemoryFullTextLanguage.Portuguese));
        Assert.False(MongoMemoryTextIndex.NeedsRebuild(TextIndex("none"), MemoryFullTextLanguage.Simple));
        Assert.False(MongoMemoryTextIndex.NeedsRebuild(TextIndex(null), MemoryFullTextLanguage.English));
        Assert.False(MongoMemoryTextIndex.NeedsRebuild(null, MemoryFullTextLanguage.Portuguese));
    }
}
