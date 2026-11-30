using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>Per-user display preferences (table <c>lari_user_preferences</c>, primary key tenant and user, one JSONB document).</summary>
public sealed class PostgresUserPreferencesStore : PostgresStoreBase, IUserPreferencesStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_user_preferences (
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, user_id)
        );
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_user_preferences</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresUserPreferencesStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>The tenant and user ids are trimmed and lower-cased; a blank id throws <see cref="ArgumentException"/>.</remarks>
    public async ValueTask<UserPreferences?> GetAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_user_preferences WHERE tenant_id = $1 AND user_id = $2",
            connection)
        {
            Parameters =
            {
                new() { Value = NormalizePart(tenantId, nameof(tenantId)) },
                new() { Value = NormalizePart(userId, nameof(userId)) }
            }
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<UserPreferences>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    /// <remarks>Stores a copy with the tenant and user ids normalized (trimmed, lower-cased) and the values dictionary copied; returns the stored preferences.</remarks>
    /// <exception cref="ArgumentException">The tenant id or user id is blank.</exception>
    public async ValueTask<UserPreferences> UpsertAsync(UserPreferences preferences, CancellationToken cancellationToken = default)
    {
        var saved = preferences with
        {
            TenantId = NormalizePart(preferences.TenantId, nameof(preferences.TenantId)),
            UserId = NormalizePart(preferences.UserId, nameof(preferences.UserId)),
            Values = new Dictionary<string, string>(preferences.Values ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        };
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_user_preferences (tenant_id, user_id, data) VALUES ($1, $2, $3) ON CONFLICT (tenant_id, user_id) DO UPDATE SET data = EXCLUDED.data",
            connection)
        {
            Parameters =
            {
                new() { Value = saved.TenantId },
                new() { Value = saved.UserId },
                JsonbParameter(Serialize(saved))
            }
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
        return saved;
    }

    private static string NormalizePart(string value, string parameterName)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Value is required.", parameterName) : value.Trim().ToLowerInvariant();
}
