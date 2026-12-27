using Lari.AI.ContractTests.Memory;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Memory;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="MemoryBackendContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection("PostgreSQL memory tables")]
public sealed class PostgresFullTextMemoryBackendContractTests : MemoryBackendContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override bool SupportsContentLookup => true;

    protected override bool RefusesDuplicateContent => true;

    protected override async Task<IMemoryBackend?> CreateBackendAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresFullTextMemoryBackend(_dataSource);
    }

    protected override async ValueTask DisposeBackendAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_memories", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
