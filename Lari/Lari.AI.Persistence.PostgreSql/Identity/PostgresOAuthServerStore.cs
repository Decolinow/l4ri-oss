using System.Text.Json;
using Lari.AI.Core.Identity.OAuthServer;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>
/// Durable <see cref="IOAuthServerStore"/> (tables <c>lari_oauth_link_clients</c>, <c>lari_oauth_link_grants</c> and
/// <c>lari_oauth_link_user_markers</c>). Only hashes of
/// secrets and tokens are stored; a grant is changed only when its version still matches.
/// </summary>
public sealed class PostgresOAuthServerStore : PostgresStoreBase, IOAuthServerStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_oauth_link_clients (
            tenant_id TEXT PRIMARY KEY,
            client_id TEXT NOT NULL UNIQUE,
            data JSONB NOT NULL
        );
        CREATE TABLE IF NOT EXISTS lari_oauth_link_grants (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            code_hash TEXT NOT NULL UNIQUE,
            access_hash TEXT NOT NULL UNIQUE,
            refresh_hash TEXT NOT NULL UNIQUE,
            previous_refresh_hash TEXT,
            refresh_expires_at TIMESTAMPTZ NOT NULL,
            version BIGINT NOT NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_oauth_link_grants_user ON lari_oauth_link_grants (tenant_id, user_id);
        CREATE INDEX IF NOT EXISTS ix_lari_oauth_link_grants_previous ON lari_oauth_link_grants (previous_refresh_hash);
        CREATE TABLE IF NOT EXISTS lari_oauth_link_user_markers (
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            marker TEXT NOT NULL,
            PRIMARY KEY (tenant_id, user_id)
        );
        """;

    /// <summary>Creates the store over the given data source; the tables are created on first use.</summary>
    public PostgresOAuthServerStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    public ValueTask<OAuthLinkClient?> GetClientAsync(string clientId, CancellationToken cancellationToken = default)
        => ReadOneAsync<OAuthLinkClient>(
            "SELECT data FROM lari_oauth_link_clients WHERE client_id = @value", cancellationToken, ("value", clientId));

    /// <inheritdoc />
    public ValueTask<OAuthLinkClient?> GetClientByTenantAsync(string tenantId, CancellationToken cancellationToken = default)
        => ReadOneAsync<OAuthLinkClient>(
            "SELECT data FROM lari_oauth_link_clients WHERE tenant_id = @value", cancellationToken, ("value", tenantId));

    /// <inheritdoc />
    public async ValueTask SaveClientAsync(OAuthLinkClient client, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_oauth_link_clients (tenant_id, client_id, data) VALUES (@tenant, @client, @data) "
            + "ON CONFLICT (tenant_id) DO UPDATE SET client_id = EXCLUDED.client_id, data = EXCLUDED.data",
            connection);
        command.Parameters.AddWithValue("tenant", client.TenantId);
        command.Parameters.AddWithValue("client", client.ClientId);
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(client)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask AddGrantAsync(OAuthLinkGrant grant, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_oauth_link_grants WHERE refresh_expires_at <= now(); "
            + "INSERT INTO lari_oauth_link_grants (id, tenant_id, user_id, code_hash, access_hash, refresh_hash, previous_refresh_hash, "
            + "refresh_expires_at, version, data) VALUES (@id, @tenant, @user, @code, @access, @refresh, @previous, @expires, @version, @data)",
            connection);
        Bind(command, grant);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<OAuthLinkGrant?> GetGrantAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
        => await ReadOneAsync<OAuthLinkGrant>(
            "SELECT data FROM lari_oauth_link_grants WHERE tenant_id = @tenant AND id = @id", cancellationToken, ("tenant", tenantId), ("id", id));

    /// <inheritdoc />
    public ValueTask<OAuthLinkGrant?> FindByAccessTokenAsync(string hash, CancellationToken cancellationToken = default)
        => ReadOneAsync<OAuthLinkGrant>(
            "SELECT data FROM lari_oauth_link_grants WHERE access_hash = @value", cancellationToken, ("value", hash));

    /// <inheritdoc />
    public ValueTask<OAuthLinkGrant?> FindByRefreshTokenAsync(string hash, CancellationToken cancellationToken = default)
        => ReadOneAsync<OAuthLinkGrant>(
            "SELECT data FROM lari_oauth_link_grants WHERE refresh_hash = @value OR previous_refresh_hash = @value",
            cancellationToken,
            ("value", hash));

    /// <inheritdoc />
    public ValueTask<OAuthLinkGrant?> FindByCodeAsync(string hash, CancellationToken cancellationToken = default)
        => ReadOneAsync<OAuthLinkGrant>(
            "SELECT data FROM lari_oauth_link_grants WHERE code_hash = @value", cancellationToken, ("value", hash));

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<OAuthLinkGrant>> ListGrantsAsync(
        string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_oauth_link_grants WHERE tenant_id = @tenant"
            + (userId is null ? string.Empty : " AND user_id = @user")
            + " ORDER BY id DESC",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        if (userId is not null)
        {
            command.Parameters.AddWithValue("user", userId);
        }

        var grants = new List<OAuthLinkGrant>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            grants.Add(JsonSerializer.Deserialize<OAuthLinkGrant>(reader.GetString(0), JsonOptions)!);
        }

        return grants;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryReplaceGrantAsync(
        OAuthLinkGrant grant, long expectedVersion, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_oauth_link_grants SET access_hash = @access, refresh_hash = @refresh, previous_refresh_hash = @previous, "
            + "refresh_expires_at = @expires, version = @version, data = @data WHERE id = @id AND version = @expected",
            connection);
        Bind(command, grant);
        command.Parameters.AddWithValue("expected", expectedVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async ValueTask SetUserMarkerAsync(
        string tenantId, string userId, string marker, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_oauth_link_user_markers (tenant_id, user_id, marker) VALUES (@tenant, @user, @marker) "
            + "ON CONFLICT (tenant_id, user_id) DO UPDATE SET marker = EXCLUDED.marker",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("marker", marker);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<string?> GetUserMarkerAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT marker FROM lari_oauth_link_user_markers WHERE tenant_id = @tenant AND user_id = @user", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static void Bind(NpgsqlCommand command, OAuthLinkGrant grant)
    {
        command.Parameters.AddWithValue("id", grant.Id);
        command.Parameters.AddWithValue("tenant", grant.TenantId);
        command.Parameters.AddWithValue("user", grant.UserId);
        command.Parameters.AddWithValue("code", grant.CodeHash);
        command.Parameters.AddWithValue("access", grant.AccessTokenHash);
        command.Parameters.AddWithValue("refresh", grant.RefreshTokenHash);
        command.Parameters.AddWithValue("previous", (object?)grant.PreviousRefreshTokenHash ?? DBNull.Value);
        command.Parameters.Add(PostgresSql.Timestamp("expires", grant.RefreshExpiresAt));
        command.Parameters.AddWithValue("version", grant.Version);
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(grant)));
    }

    private async ValueTask<T?> ReadOneAsync<T>(string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
        where T : class
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteScalarAsync(cancellationToken) is string json
            ? JsonSerializer.Deserialize<T>(json, JsonOptions)
            : null;
    }
}
