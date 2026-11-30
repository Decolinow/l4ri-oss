using Lari.AI.ContractTests.Conversations;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.MongoDB.Conversations;
using Lari.AI.Core.Conversations.Domain;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="ChatStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoChatStoreContractTests : ChatStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<(IChatSessionStore Sessions, IChatMessageStore Messages)?> CreateStoresAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_chat"));
        if (_database is null)
        {
            return null;
        }

        var sessions = new MongoChatSessionStore(_database);
        var messages = new MongoChatStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(async () =>
            {
                await sessions.MigrateAsync(CancellationToken.None);
                await messages.MigrateAsync(CancellationToken.None);
            }))
        {
            _database = null;
            return null;
        }

        return (sessions, messages);
    }

    protected override async ValueTask DisposeStoresAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}

/// <summary>MongoDB specifics of the message sequence that the shared suite cannot express.</summary>
public sealed class MongoChatStoreSequenceTests
{
    [Fact]
    public async Task History_ReadsDocumentsWrittenWithoutASequence()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_chat_seq"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var store = new MongoChatStore(database);
            var session = Guid.NewGuid();
            await store.AddAsync(
                new ChatMessageRecord(Guid.NewGuid(), session, ChatRole.User, DateTimeOffset.UtcNow) { TenantId = "t", Content = "old" },
                TestContext.Current.CancellationToken);
            await database.GetCollection<BsonDocument>("chat_messages").UpdateManyAsync(
                FilterDefinition<BsonDocument>.Empty,
                Builders<BsonDocument>.Update.Unset("Sequence"),
                cancellationToken: TestContext.Current.CancellationToken);

            var loaded = Assert.Single(await store.GetHistoryAsync(session, "t", 10, TestContext.Current.CancellationToken));

            Assert.Equal("old", loaded.Content);
            Assert.Equal(0, loaded.Sequence);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }
}
