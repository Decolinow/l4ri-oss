using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Persistence.MongoDB.Conversations;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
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
