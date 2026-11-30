using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Modules;

/// <summary>Durable <see cref="ICapabilityBackendBindingStore"/>: one binding per (tenant, category, capability).</summary>
public sealed class PostgresCapabilityBackendBindingStore : PostgresStoreBase, ICapabilityBackendBindingStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_capability_backend_bindings (
            tenant_id TEXT NOT NULL,
            category INT NOT NULL,
            capability TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, category, capability)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_capability_backend_bindings</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresCapabilityBackendBindingStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>Returns the name of the bound module, or <c>null</c> when the tenant has no binding for the category and capability.</remarks>
    public async ValueTask<string?> GetAsync(string tenantId, ModuleCategory category, string capability, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_capability_backend_bindings WHERE tenant_id = @tenant AND category = @category AND capability = @capability",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("category", (int)category);
        command.Parameters.AddWithValue("capability", capability);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<CapabilityBackendBinding>(reader.GetString(0)).ModuleName : null;
    }

    /// <inheritdoc />
    /// <remarks>An upsert on <c>(tenant_id, category, capability)</c> that stores a freshly created default binding for the module.</remarks>
    public async ValueTask UpsertAsync(string tenantId, ModuleCategory category, string capability, string moduleName, CancellationToken cancellationToken = default)
    {
        var binding = CapabilityBackendBinding.CreateDefault(tenantId, category, capability, moduleName);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_capability_backend_bindings (tenant_id, category, capability, data) VALUES (@tenant, @category, @capability, @data) "
            + "ON CONFLICT (tenant_id, category, capability) DO UPDATE SET data = EXCLUDED.data",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("category", (int)category);
        command.Parameters.AddWithValue("capability", capability);
        var data = JsonbParameter(Serialize(binding));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Ordered by category and then capability.</remarks>
    public async ValueTask<IReadOnlyList<CapabilityBackendBinding>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_capability_backend_bindings WHERE tenant_id = @tenant ORDER BY category, capability", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        var bindings = new List<CapabilityBackendBinding>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) bindings.Add(Deserialize<CapabilityBackendBinding>(reader.GetString(0)));
        return bindings;
    }
}
