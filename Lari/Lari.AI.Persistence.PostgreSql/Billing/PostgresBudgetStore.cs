using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Billing;

/// <summary>Durable <see cref="IBudgetStore"/>: one JSONB budget per (tenant, id).</summary>
public sealed class PostgresBudgetStore : PostgresStoreBase, IBudgetStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_budgets (
            tenant_id TEXT NOT NULL,
            id UUID NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, id)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_budgets</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresBudgetStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    public async ValueTask<LariBudget?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT data FROM lari_budgets WHERE tenant_id = @tenant AND id = @id", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<LariBudget>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    /// <remarks>Ordered in memory by user id (ordinal) and then by limit type.</remarks>
    public async ValueTask<IReadOnlyList<LariBudget>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT data FROM lari_budgets WHERE tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        var budgets = new List<LariBudget>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) budgets.Add(Deserialize<LariBudget>(reader.GetString(0)));
        return budgets.OrderBy(b => b.UserId, StringComparer.Ordinal).ThenBy(b => b.LimitType).ToArray();
    }

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (tenant_id, id) DO UPDATE</c>; a budget without a tenant id is stored under the empty tenant.</remarks>
    public async ValueTask UpsertAsync(LariBudget budget, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_budgets (tenant_id, id, data) VALUES (@tenant, @id, @data) ON CONFLICT (tenant_id, id) DO UPDATE SET data = EXCLUDED.data",
            connection);
        command.Parameters.AddWithValue("tenant", budget.TenantId ?? string.Empty);
        command.Parameters.AddWithValue("id", budget.Id);
        var data = JsonbParameter(Serialize(budget));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_budgets WHERE tenant_id = @tenant AND id = @id", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }
}
