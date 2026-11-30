using Lari.AI.ContractTests.Memory;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Memory;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Opens a PostgreSQL full-text backend for a language and drops its table afterwards (needs the unaccent extension to be creatable or present).</summary>
internal sealed class PostgresLanguageBackendHost
{
    private NpgsqlDataSource? _dataSource;

    public async Task<IMemoryBackend?> CreateAsync(MemoryFullTextOptions options)
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresFullTextMemoryBackend(_dataSource, options);
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_memories", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}

/// <summary>Runs the Portuguese language contract against a real PostgreSQL instance.</summary>
[Collection("PostgreSQL memory tables")]
public sealed class PostgresFullTextPortugueseContractTests : PortugueseMemoryBackendContractTests
{
    private readonly PostgresLanguageBackendHost _host = new();

    protected override Task<IMemoryBackend?> CreateBackendAsync(MemoryFullTextOptions options) => _host.CreateAsync(options);

    protected override ValueTask DisposeBackendAsync() => _host.DisposeAsync();
}

/// <summary>Runs the English language contract against a real PostgreSQL instance.</summary>
[Collection("PostgreSQL memory tables")]
public sealed class PostgresFullTextEnglishContractTests : EnglishMemoryBackendContractTests
{
    private readonly PostgresLanguageBackendHost _host = new();

    protected override Task<IMemoryBackend?> CreateBackendAsync(MemoryFullTextOptions options) => _host.CreateAsync(options);

    protected override ValueTask DisposeBackendAsync() => _host.DisposeAsync();
}
