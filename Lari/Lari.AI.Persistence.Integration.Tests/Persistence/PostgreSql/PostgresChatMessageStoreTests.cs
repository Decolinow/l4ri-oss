using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Microsoft.Extensions.AI;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Chat history on PostgreSQL: latest-N window in chronological order, per-session isolation, AI content round trip.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresChatMessageStoreTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_chat_messages", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task History_ReturnsTheLatestWindowOldestFirstAndStaysInsideTheSession()
    {
        if (_dataSource is null) return;
        var store = new PostgresChatMessageStore(_dataSource);
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        for (var i = 0; i < 5; i++)
            await store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), s1, ChatRole.User, T0.AddMinutes(i)) { Content = $"m{i}", TenantId = "tenant-a" }, Ct);
        await store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), s2, ChatRole.User, T0) { Content = "other", TenantId = "tenant-a" }, Ct);

        Assert.Equal(["m2", "m3", "m4"], (await store.GetHistoryAsync(s1, "tenant-a", 3, Ct)).Select(m => m.Content));
        Assert.Equal(5, (await store.GetHistoryAsync(s1, "tenant-a", 50, Ct)).Count);
        Assert.Equal(["other"], (await store.GetHistoryAsync(s2, "tenant-a", 50, Ct)).Select(m => m.Content));
        Assert.Empty(await store.GetHistoryAsync(Guid.NewGuid(), "tenant-a", 50, Ct));
    }

    [Fact]
    public async Task Message_RoundTripsAiContentRunIdAndMetadata()
    {
        if (_dataSource is null) return;
        var store = new PostgresChatMessageStore(_dataSource);
        var session = Guid.NewGuid();
        var run = Guid.NewGuid();
        var message = new ChatMessageRecord(Guid.NewGuid(), session, ChatRole.Assistant, T0)
        {
            Content = "hi",
            TenantId = "tenant-a",
            RunId = run,
            Metadata = new() { ["k"] = "v" },
            AIContents = [new TextContent("hello"), new FunctionCallContent("c1", "tool", new Dictionary<string, object?> { ["a"] = "b" })]
        };
        await store.AddAsync(message, Ct);

        var loaded = Assert.Single(await store.GetHistoryAsync(session, "tenant-a", 10, Ct));
        Assert.Equal(run, loaded.RunId);
        Assert.Equal("v", loaded.Metadata["k"]);
        Assert.Equal("hello", Assert.IsType<TextContent>(loaded.AIContents[0]).Text);
        Assert.Equal("tool", Assert.IsType<FunctionCallContent>(loaded.AIContents[1]).Name);
    }

    [Fact]
    public async Task GetBefore_ReturnsThePreviousPageOldestFirstScopedToTheSessionAndTenant()
    {
        if (_dataSource is null) return;
        var store = new PostgresChatMessageStore(_dataSource);
        var session = Guid.NewGuid();
        for (var i = 0; i < 5; i++)
            await store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), session, ChatRole.User, T0.AddMinutes(i)) { Content = $"m{i}", TenantId = "tenant-a" }, Ct);
        await store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), Guid.NewGuid(), ChatRole.User, T0) { Content = "other", TenantId = "tenant-a" }, Ct);
        var newest = (await store.GetHistoryAsync(session, "tenant-a", 2, Ct))[0];

        var previous = await store.GetBeforeAsync(session, "tenant-a", newest.Sequence, 2, Ct);

        Assert.Equal(["m1", "m2"], previous.Select(m => m.Content));
        Assert.Equal(["m0"], (await store.GetBeforeAsync(session, "tenant-a", previous[0].Sequence, 2, Ct)).Select(m => m.Content));
        Assert.Empty(await store.GetBeforeAsync(session, "tenant-b", newest.Sequence, 2, Ct));
        Assert.Empty(await store.GetBeforeAsync(session, "tenant-a", newest.Sequence, 0, Ct));
    }

    [Fact]
    public async Task History_IsScopedToTheTenant()
    {
        if (_dataSource is null) return;
        var store = new PostgresChatMessageStore(_dataSource);
        var session = Guid.NewGuid();
        await store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), session, ChatRole.User, T0) { Content = "a", TenantId = "tenant-a" }, Ct);
        await store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), session, ChatRole.User, T0.AddMinutes(1)) { Content = "b", TenantId = "tenant-b" }, Ct);
        await store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), session, ChatRole.User, T0.AddMinutes(2)) { Content = "legacy" }, Ct);

        Assert.Equal(["a"], (await store.GetHistoryAsync(session, "tenant-a", 50, Ct)).Select(m => m.Content));
        Assert.Equal(["b"], (await store.GetHistoryAsync(session, "tenant-b", 50, Ct)).Select(m => m.Content));
    }
}
