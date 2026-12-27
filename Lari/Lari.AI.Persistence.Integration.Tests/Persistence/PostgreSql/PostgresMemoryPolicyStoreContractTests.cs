using Lari.AI.ContractTests;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Memory;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="MemoryPolicyStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresMemoryPolicyStoreContractTests : MemoryPolicyStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IMemoryPolicyStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresMemoryPolicyStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await PostgresStoreTables.DropAsync(_dataSource);
            await _dataSource.DisposeAsync();
        }
    }
}

/// <summary>Runs the shared <see cref="MemoryAuditStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresMemoryAuditStoreContractTests : MemoryAuditStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IMemoryAuditStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresMemoryAuditStore(_dataSource);
    }

    [Fact]
    public async Task Redaction_AlsoRewritesTheJsonCopyOfTheEntry_AndRepairFixesOlderRows()
    {
        Assert.SkipWhen(_dataSource is null, "PostgreSQL is not available.");
        var ct = TestContext.Current.CancellationToken;
        var store = new PostgresMemoryAuditStore(_dataSource!);
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        MemoryAuditEntry Entry(MemoryAuditAction action, string? memoryId) =>
            new(Guid.CreateVersion7(), tenant, "user-a", action, "secret text", now) { MemoryId = memoryId, Tags = ["secret-tag"] };
        await store.RecordAsync(Entry(MemoryAuditAction.Write, "memory-1"), ct);
        await store.RecordAsync(Entry(MemoryAuditAction.Search, null), ct);

        await store.MarkDeletedAsync(tenant, "memory-1", now, ct);
        await store.RedactSearchDetailsAsync(tenant, null, null, now, ct);

        Assert.Equal(0, await CountSecretJsonAsync(tenant, ct));

        // A row redacted before the JSON copy was redacted still holds the excerpt until the repair runs.
        await using (var undo = _dataSource!.CreateCommand(
            "UPDATE lari_memory_audit_log SET data = jsonb_set(data, '{Detail}', '\"secret text\"') WHERE tenant_id = @tenant"))
        {
            undo.Parameters.AddWithValue("tenant", tenant);
            await undo.ExecuteNonQueryAsync(ct);
        }

        Assert.Equal(2, await store.RepairRedactedRowsAsync(ct));
        Assert.Equal(0, await CountSecretJsonAsync(tenant, ct));
    }

    private async Task<long> CountSecretJsonAsync(string tenant, CancellationToken cancellationToken)
    {
        await using var command = _dataSource!.CreateCommand(
            "SELECT count(*) FROM lari_memory_audit_log WHERE tenant_id = @tenant AND data::text LIKE '%secret%'");
        command.Parameters.AddWithValue("tenant", tenant);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await PostgresStoreTables.DropAsync(_dataSource);
            await _dataSource.DisposeAsync();
        }
    }
}
