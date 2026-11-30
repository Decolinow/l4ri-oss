using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Catalogs;

/// <summary>
/// Shared storage for the tenant-aware catalogs (prompts, skills, placeholders). An empty tenant id is the shared default; a
/// tenant entry with the same key overrides it. Entries are JSONB under (tenant, key), so the unique key makes an upsert
/// replace in place, and a read merges the tenant's rows over the shared ones.
/// </summary>
public abstract class PostgresTenantCatalogBase<T> : PostgresStoreBase
{
    private readonly string _table;
    private readonly Func<T, string> _tenantOf;
    private readonly Func<T, string> _keyOf;
    private readonly Func<T, string?> _ownerOf;
    private readonly Func<string, string> _normalizeKey;

    /// <summary>Sets up the catalog over a table named <paramref name="table"/> with the columns <c>tenant_id</c>, <c>item_key</c>, <c>owner_module</c> and a JSONB <c>data</c>; the table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the catalog opens its connections from.</param>
    /// <param name="table">The table name. It is interpolated into SQL, so it must be a trusted constant, never user input.</param>
    /// <param name="tenantOf">Reads the tenant id of an entry; the empty string marks a shared entry.</param>
    /// <param name="keyOf">Reads the key (or name) of an entry.</param>
    /// <param name="ownerOf">Reads the owner module of an entry, or <c>null</c> when the catalog has no such concept.</param>
    /// <param name="normalizeKey">Normalizes a key for lookup and removal (for example trim and lower-case).</param>
    protected PostgresTenantCatalogBase(
        NpgsqlDataSource dataSource, string table, Func<T, string> tenantOf, Func<T, string> keyOf, Func<T, string?> ownerOf,
        Func<string, string> normalizeKey)
        : base(dataSource, $"""
            CREATE TABLE IF NOT EXISTS {table} (
                tenant_id TEXT NOT NULL,
                item_key TEXT NOT NULL,
                owner_module TEXT NULL,
                data JSONB NOT NULL,
                PRIMARY KEY (tenant_id, item_key)
            );
            """)
    {
        _table = table;
        _tenantOf = tenantOf;
        _keyOf = keyOf;
        _ownerOf = ownerOf;
        _normalizeKey = normalizeKey;
    }

    /// <summary>Lists the shared entries and then the tenant's own, merged by key (the tenant's entry replaces the shared one), ordered by key ignoring case.</summary>
    /// <param name="tenantId">The tenant whose entries are merged over the shared ones; empty for the shared entries only.</param>
    /// <param name="ownerModule">When not <c>null</c>, only entries of this owner module are returned.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The merged entries.</returns>
    protected async ValueTask<IReadOnlyList<T>> ListCoreAsync(string tenantId, string? ownerModule, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var merged = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);

        // Shared rows first, then the tenant's own, so a tenant entry replaces the shared one with the same key.
        foreach (var scope in string.IsNullOrEmpty(tenantId) ? new[] { string.Empty } : new[] { string.Empty, tenantId })
        {
            await using var command = new NpgsqlCommand(
                $"SELECT data FROM {_table} WHERE tenant_id = @tenant AND (@owner::text IS NULL OR owner_module = @owner::text)", connection);
            command.Parameters.AddWithValue("tenant", scope);
            command.Parameters.AddWithValue("owner", (object?)ownerModule ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var item = Deserialize<T>(reader.GetString(0));
                merged[_keyOf(item)] = item;
            }
        }

        return merged.Values.OrderBy(item => _keyOf(item), StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Reads one entry by key, looking at the tenant's own row first and then at the shared (empty tenant) row.</summary>
    /// <param name="key">The key; passed through the normalizer first.</param>
    /// <param name="tenantId">The tenant to look in before the shared entries.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The entry, or <c>default</c> when there is none.</returns>
    protected async ValueTask<T?> GetCoreAsync(string key, string tenantId, CancellationToken cancellationToken)
    {
        key = _normalizeKey(key);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        foreach (var scope in string.IsNullOrEmpty(tenantId) ? new[] { string.Empty } : new[] { tenantId, string.Empty })
        {
            await using var command = new NpgsqlCommand($"SELECT data FROM {_table} WHERE tenant_id = @tenant AND item_key = @key", connection);
            command.Parameters.AddWithValue("tenant", scope);
            command.Parameters.AddWithValue("key", key);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) return Deserialize<T>(reader.GetString(0));
        }

        return default;
    }

    /// <summary>Inserts or replaces the entry under its tenant and key (the key is stored as read from the entry, without normalization).</summary>
    /// <param name="item">The entry to store.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    protected async ValueTask UpsertCoreAsync(T item, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {_table} (tenant_id, item_key, owner_module, data) VALUES (@tenant, @key, @owner, @data) "
            + "ON CONFLICT (tenant_id, item_key) DO UPDATE SET owner_module = EXCLUDED.owner_module, data = EXCLUDED.data",
            connection);
        command.Parameters.AddWithValue("tenant", _tenantOf(item));
        command.Parameters.AddWithValue("key", _keyOf(item));
        command.Parameters.AddWithValue("owner", (object?)_ownerOf(item) ?? DBNull.Value);
        var data = JsonbParameter(Serialize(item));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Deletes the entry of exactly this tenant and key; shared entries are only removed with an empty tenant id.</summary>
    /// <param name="key">The key; passed through the normalizer first.</param>
    /// <param name="tenantId">The tenant that owns the entry.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns><c>true</c> when a row was deleted.</returns>
    protected async ValueTask<bool> RemoveCoreAsync(string key, string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"DELETE FROM {_table} WHERE tenant_id = @tenant AND item_key = @key", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("key", _normalizeKey(key));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }
}
