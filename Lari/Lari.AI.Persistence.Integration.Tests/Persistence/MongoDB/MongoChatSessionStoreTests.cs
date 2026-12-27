using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Persistence.MongoDB.Conversations;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Chat sessions on MongoDB: a delete removes the messages only together with the caller's own session.</summary>
public sealed class MongoChatSessionStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task<(MongoChatSessionStore Sessions, MongoChatStore Messages)> CreateStoresAsync()
    {
        var (sessions, messages, _) = await CreateStoresWithDatabaseAsync();
        return (sessions, messages);
    }

    private static async Task<(MongoChatSessionStore Sessions, MongoChatStore Messages, IMongoDatabase Database)>
        CreateStoresWithDatabaseAsync()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_chat_session_test"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        return (new MongoChatSessionStore(database), new MongoChatStore(database), database);
    }

    private static Task<long> CountAsync(IMongoDatabase database, string collection)
        => database.GetCollection<BsonDocument>(collection)
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: Ct);

    private static Task RemoveRowsAsync(IMongoDatabase database, string collection)
        => database.GetCollection<BsonDocument>(collection)
            .DeleteManyAsync(FilterDefinition<BsonDocument>.Empty, Ct);

    private static async Task AddMessageAsync(MongoChatStore messages, Guid sessionId, string tenantId)
        => await messages.AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, T0) { Content = "one", TenantId = tenantId }, Ct);

    [Fact]
    public async Task UsageNestedByAnEarlierVersion_IsReadPerModel_AndKeepsCounting()
    {
        var (sessions, _, database) = await CreateStoresWithDatabaseAsync();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);

        // The update an earlier version sent: the model id went into the field path as it is, so each dot nested one level.
        const string path = "ModelUsage.google-gemini|gemini-3.8-flash";
        await database.GetCollection<ChatSession>("chat_sessions").UpdateOneAsync(
            session => session.Id == id,
            Builders<ChatSession>.Update
                .Inc($"{path}.Tokens.InputTokens", 10)
                .Inc($"{path}.Tokens.OutputTokens", 20)
                .Inc($"{path}.Cost", 0.5m)
                .Set($"{path}.Provider", "google-gemini")
                .Set($"{path}.ModelId", "gemini-3.8-flash"),
            cancellationToken: Ct);

        var before = Assert.Single((await sessions.GetAsync(id, "tenant-a", Ct))!.ModelUsage);
        var after = Assert.Single((await sessions.IncrementUsageAsync(
            id, "tenant-a", "google-gemini", "gemini-3.8-flash", new TokenUsage(1, 2), 0.25m, "USD", Ct))!.ModelUsage);

        Assert.Equal("google-gemini|gemini-3.8-flash", before.Key);
        Assert.Equal((10, 20, 0.5m), (before.Value.Tokens.InputTokens, before.Value.Tokens.OutputTokens, before.Value.Cost));
        Assert.Equal("google-gemini|gemini-3.8-flash", after.Key);
        Assert.Equal((11, 22, 0.75m), (after.Value.Tokens.InputTokens, after.Value.Tokens.OutputTokens, after.Value.Cost));
    }

    [Fact]
    public async Task Delete_ThatFailsInTheMiddleOfTheTransaction_KeepsEverything_AndCanBeRepeated()
    {
        var (sessions, messages, database) = await CreateStoresWithDatabaseAsync();
        var hello = await database.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: Ct);
        if (!hello.Contains("setName")) Assert.Skip("The MongoDB server has no transactions (it is not a replica set member).");

        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);
        await AddMessageAsync(messages, id, "tenant-a");
        await AddMessageAsync(messages, id, "tenant-a");

        // Cancel as soon as the messages are being deleted: the steps after it cannot run, inside the same transaction.
        using var failure = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reached = false;
        var settings = MongoClientSettings.FromConnectionString(IntegrationInfrastructure.MongoConnection);
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(started =>
        {
            if (started.CommandName == "delete" && started.Command["delete"].AsString == "chat_messages")
            {
                reached = true;
                failure.Cancel();
            }
        });
        using var client = new MongoClient(settings);
        var interrupted = new MongoChatSessionStore(client.GetDatabase(database.DatabaseNamespace.DatabaseName));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await interrupted.DeleteAsync(id, "tenant-a", failure.Token));

        Assert.True(reached);
        Assert.Equal(1, await CountAsync(database, "chat_sessions"));
        Assert.Equal(2, await CountAsync(database, "chat_messages"));
        Assert.Equal(1, await CountAsync(database, "chat_message_counters"));

        await sessions.DeleteAsync(id, "tenant-a", Ct);

        Assert.Equal(0, await CountAsync(database, "chat_sessions"));
        Assert.Equal(0, await CountAsync(database, "chat_messages"));
        Assert.Equal(0, await CountAsync(database, "chat_message_counters"));
    }

    [Fact]
    public async Task Delete_ByAnotherTenant_KeepsTheMessages()
    {
        var (sessions, messages) = await CreateStoresAsync();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);
        await messages.AddAsync(new ChatMessageRecord(Guid.NewGuid(), id, ChatRole.User, T0) { Content = "one", TenantId = "tenant-a" }, Ct);

        await sessions.DeleteAsync(id, "tenant-b", Ct);

        Assert.NotNull(await sessions.GetAsync(id, "tenant-a", Ct));
        Assert.Single(await messages.GetHistoryAsync(id, "tenant-a", 50, Ct));
    }

    [Fact]
    public async Task Delete_ByTheOwningTenant_RemovesSessionAndMessages()
    {
        var (sessions, messages) = await CreateStoresAsync();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);
        await messages.AddAsync(new ChatMessageRecord(Guid.NewGuid(), id, ChatRole.User, T0) { Content = "one", TenantId = "tenant-a" }, Ct);

        await sessions.DeleteAsync(id, "tenant-a", Ct);

        Assert.Null(await sessions.GetAsync(id, "tenant-a", Ct));
        Assert.Empty(await messages.GetHistoryAsync(id, "tenant-a", 50, Ct));
    }

    [Fact]
    public async Task Delete_WhenTheParentIsStillPresent_RemovesSessionMessagesAndCounter()
    {
        // State left by a delete that failed at the message step: the parent survives with its children.
        var (sessions, messages, database) = await CreateStoresWithDatabaseAsync();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);
        await AddMessageAsync(messages, id, "tenant-a");
        Assert.Equal(1, await CountAsync(database, "chat_message_counters"));

        await sessions.DeleteAsync(id, "tenant-a", Ct);

        Assert.Null(await sessions.GetAsync(id, "tenant-a", Ct));
        Assert.Empty(await messages.GetHistoryAsync(id, "tenant-a", 50, Ct));
        Assert.Equal(0, await CountAsync(database, "chat_message_counters"));
    }

    [Fact]
    public async Task Delete_AfterACrashThatRemovedTheParent_RemovesTheOrphanedMessagesAndCounter()
    {
        var (sessions, messages, database) = await CreateStoresWithDatabaseAsync();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);
        await AddMessageAsync(messages, id, "tenant-a");
        await RemoveRowsAsync(database, "chat_sessions");
        Assert.Equal(1, await CountAsync(database, "chat_messages"));

        await sessions.DeleteAsync(id, "tenant-a", Ct);

        Assert.Equal(0, await CountAsync(database, "chat_messages"));
        Assert.Equal(0, await CountAsync(database, "chat_message_counters"));
    }

    [Fact]
    public async Task Delete_WhenOnlyACounterIsLeft_RemovesTheCounter()
    {
        var (sessions, messages, database) = await CreateStoresWithDatabaseAsync();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);
        await AddMessageAsync(messages, id, "tenant-a");
        await RemoveRowsAsync(database, "chat_sessions");
        await RemoveRowsAsync(database, "chat_messages");
        Assert.Equal(1, await CountAsync(database, "chat_message_counters"));

        await sessions.DeleteAsync(id, "tenant-a", Ct);

        Assert.Equal(0, await CountAsync(database, "chat_message_counters"));
    }

    [Fact]
    public async Task Delete_ByAnotherTenant_KeepsSessionMessagesAndCounter()
    {
        var (sessions, messages, database) = await CreateStoresWithDatabaseAsync();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);
        await AddMessageAsync(messages, id, "tenant-a");

        await sessions.DeleteAsync(id, "tenant-b", Ct);

        Assert.NotNull(await sessions.GetAsync(id, "tenant-a", Ct));
        Assert.Single(await messages.GetHistoryAsync(id, "tenant-a", 50, Ct));
        Assert.Equal(1, await CountAsync(database, "chat_message_counters"));
    }

    [Fact]
    public async Task Delete_OfAnOrphanedSession_LeavesAnotherTenantsRowsAndCounterAlone()
    {
        // The session row of tenant A is gone (half finished delete); tenant B has a session with the same id.
        var (sessions, messages, database) = await CreateStoresWithDatabaseAsync();
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);
        await AddMessageAsync(messages, id, "tenant-a");
        await RemoveRowsAsync(database, "chat_sessions");
        await sessions.UpsertAsync(new ChatSession(id, "tenant-b", T0, "u2"), Ct);
        await AddMessageAsync(messages, id, "tenant-b");

        await sessions.DeleteAsync(id, "tenant-a", Ct);

        Assert.Empty(await messages.GetHistoryAsync(id, "tenant-a", 50, Ct));
        Assert.Single(await messages.GetHistoryAsync(id, "tenant-b", 50, Ct));
        Assert.NotNull(await sessions.GetAsync(id, "tenant-b", Ct));
        Assert.Equal(1, await CountAsync(database, "chat_message_counters"));
    }

    [Fact]
    public async Task Delete_OfAnUnknownSession_DoesNotThrowAndKeepsOtherSessions()
    {
        var (sessions, messages, database) = await CreateStoresWithDatabaseAsync();
        var kept = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(kept, "tenant-a", T0, "u1"), Ct);
        await AddMessageAsync(messages, kept, "tenant-a");

        await sessions.DeleteAsync(Guid.NewGuid(), "tenant-a", Ct);

        Assert.NotNull(await sessions.GetAsync(kept, "tenant-a", Ct));
        Assert.Single(await messages.GetHistoryAsync(kept, "tenant-a", 50, Ct));
        Assert.Equal(1, await CountAsync(database, "chat_message_counters"));
    }

    [Fact]
    public async Task Delete_OfAnotherSession_DoesNotChangeTheSequenceOfASurvivingSession()
    {
        var (sessions, messages) = await CreateStoresAsync();
        var kept = Guid.NewGuid();
        var removed = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(kept, "tenant-a", T0, "u1"), Ct);
        await sessions.UpsertAsync(new ChatSession(removed, "tenant-a", T0, "u1"), Ct);
        await AddMessageAsync(messages, kept, "tenant-a");
        await AddMessageAsync(messages, removed, "tenant-a");

        await sessions.DeleteAsync(removed, "tenant-a", Ct);
        await AddMessageAsync(messages, kept, "tenant-a");

        var history = await messages.GetHistoryAsync(kept, "tenant-a", 50, Ct);
        Assert.Equal(2, history.Count);
    }
}
