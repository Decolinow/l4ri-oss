using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Plans;

/// <summary>Durable <see cref="IPlanSettingsStore"/> in <c>lari_plan_settings</c>, one row per tenant.</summary>
public sealed class PostgresPlanSettingsStore : PostgresStoreBase, IPlanSettingsStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_plan_settings (
            tenant_id TEXT PRIMARY KEY,
            version BIGINT NOT NULL,
            settings_json JSONB NOT NULL
        );
        """;

    /// <summary>Creates the store over the given data source; the table is created on first use.</summary>
    public PostgresPlanSettingsStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    public async ValueTask<PlanSettings?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT settings_json FROM lari_plan_settings WHERE tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string json ? Deserialize<PlanSettings>(json) : null;
    }

    /// <inheritdoc />
    public async ValueTask<PlanSettings?> TrySaveAsync(PlanSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var next = settings with { Version = settings.Version + 1 };
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            settings.Version == 0
                ? "INSERT INTO lari_plan_settings (tenant_id, version, settings_json) VALUES (@tenant, @version, @json) ON CONFLICT (tenant_id) DO NOTHING"
                : "UPDATE lari_plan_settings SET version = @version, settings_json = @json WHERE tenant_id = @tenant AND version = @expected",
            connection);
        command.Parameters.AddWithValue("tenant", next.TenantId);
        command.Parameters.AddWithValue("version", next.Version);
        command.Parameters.AddWithValue("expected", settings.Version);
        var json = JsonbParameter(Serialize(next));
        json.ParameterName = "json";
        command.Parameters.Add(json);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1 ? next : null;
    }
}
