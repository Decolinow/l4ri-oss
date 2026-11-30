using Lari.AI.ContractTests.Conversations;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="ChatStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresChatStoreContractTests : ChatStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<(IChatSessionStore Sessions, IChatMessageStore Messages)?> CreateStoresAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null
            ? null
            : (new PostgresChatSessionStore(_dataSource), new PostgresChatMessageStore(_dataSource));
    }

    protected override async ValueTask DisposeStoresAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_chat_messages, lari_chat_sessions", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
