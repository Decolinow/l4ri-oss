using Lari.AI.ContractTests;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.PostgreSql.Agents;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="AgentOverrideStoreContractTests"/> suite against a real PostgreSQL instance. The fixed
/// <c>lari_agent_overrides</c> table is dropped when the test finishes.
/// </summary>
[Collection(PostgresAgentOverrideTable.CollectionName)]
public sealed class PostgresAgentOverrideStoreContractTests : AgentOverrideStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IAgentOverrideStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresAgentOverrideStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await PostgresAgentOverrideTable.DropAsync(_dataSource);
            await _dataSource.DisposeAsync();
        }
    }
}

internal static class PostgresAgentOverrideTable
{
    public const string CollectionName = "PostgreSQL agent override table";

    public static async Task DropAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_agent_overrides", connection);
        await command.ExecuteNonQueryAsync();
    }
}
