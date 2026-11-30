using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Microsoft.Extensions.AI;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Chat sessions on PostgreSQL: tenant ownership on upsert and cascade of messages on delete.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresChatSessionStoreTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_chat_messages; DROP TABLE IF EXISTS lari_chat_sessions", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    private static async Task<Guid> SeedSessionWithTwoMessagesAsync(PostgresChatSessionStore sessions, PostgresChatMessageStore messages)
    {
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);
        await messages.AddAsync(new ChatMessageRecord(Guid.NewGuid(), id, ChatRole.User, T0) { Content = "one", TenantId = "tenant-a" }, Ct);
        await messages.AddAsync(new ChatMessageRecord(Guid.NewGuid(), id, ChatRole.Assistant, T0.AddMinutes(1)) { Content = "two", TenantId = "tenant-a" }, Ct);
        return id;
    }

    [Fact]
    public async Task Delete_RemovesTheMessagesOfTheSession()
    {
        if (_dataSource is null) return;
        var sessions = new PostgresChatSessionStore(_dataSource);
        var messages = new PostgresChatMessageStore(_dataSource);
        var id = await SeedSessionWithTwoMessagesAsync(sessions, messages);

        await sessions.DeleteAsync(id, "tenant-a", Ct);

        Assert.Null(await sessions.GetAsync(id, "tenant-a", Ct));
        Assert.Empty(await messages.GetHistoryAsync(id, "tenant-a", 50, Ct));
    }

    [Fact]
    public async Task Delete_ByAnotherTenant_KeepsSessionAndMessages()
    {
        if (_dataSource is null) return;
        var sessions = new PostgresChatSessionStore(_dataSource);
        var messages = new PostgresChatMessageStore(_dataSource);
        var id = await SeedSessionWithTwoMessagesAsync(sessions, messages);

        await sessions.DeleteAsync(id, "tenant-b", Ct);

        Assert.NotNull(await sessions.GetAsync(id, "tenant-a", Ct));
        Assert.Equal(2, (await messages.GetHistoryAsync(id, "tenant-a", 50, Ct)).Count);
    }

    [Fact]
    public async Task Upsert_WithAnotherTenantsSessionId_Throws()
    {
        if (_dataSource is null) return;
        var sessions = new PostgresChatSessionStore(_dataSource);
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await sessions.UpsertAsync(new ChatSession(id, "tenant-b", T0, "u2"), Ct));

        var kept = await sessions.GetAsync(id, "tenant-a", Ct);
        Assert.NotNull(kept);
        Assert.Equal("u1", kept!.UserId);
        Assert.Null(await sessions.GetAsync(id, "tenant-b", Ct));
    }

    [Fact]
    public async Task Upsert_SameTenant_Updates()
    {
        if (_dataSource is null) return;
        var sessions = new PostgresChatSessionStore(_dataSource);
        var id = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1"), Ct);

        await sessions.UpsertAsync(new ChatSession(id, "tenant-a", T0, "u1") { Title = "renamed" }, Ct);

        Assert.Equal("renamed", (await sessions.GetAsync(id, "tenant-a", Ct))!.Title);
    }
}
