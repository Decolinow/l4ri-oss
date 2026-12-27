using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>
/// PostgreSQL <see cref="IUserAccessStore"/> in <c>lari_user_accounts</c> (primary key <c>(tenant_id, user_id)</c>, the account as JSONB). Unique indexes
/// make the email unique per tenant and the user name unique per tenant when set. Lookup values are compared as given, without normalization.
/// </summary>
public sealed class PostgresUserAccessStore : PostgresStoreBase, IUserAccessStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_user_accounts (
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            email TEXT NOT NULL,
            user_name TEXT NULL,
            data JSONB NOT NULL,
            PRIMARY KEY (tenant_id, user_id)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_user_accounts_email
            ON lari_user_accounts (tenant_id, email);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_user_accounts_username
            ON lari_user_accounts (tenant_id, user_name) WHERE user_name IS NOT NULL;
        """;

    /// <summary>Creates the store over the given data source; the <c>lari_user_accounts</c> table and its unique indexes are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresUserAccessStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    public async ValueTask<bool> AnyAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM lari_user_accounts WHERE tenant_id = $1)", connection)
        {
            Parameters = { new() { Value = tenantId } }
        };

        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <inheritdoc />
    public ValueTask<UserAccessAccount?> GetByIdAsync(
        string tenantId, string userId, CancellationToken cancellationToken = default)
        => QuerySingleAsync(
            "SELECT data FROM lari_user_accounts WHERE tenant_id = $1 AND user_id = $2",
            [tenantId, userId], cancellationToken);

    /// <inheritdoc />
    /// <remarks>Matches the stored <c>email</c> column exactly (case-sensitive); callers normalize the email before saving and looking up.</remarks>
    public ValueTask<UserAccessAccount?> GetByEmailAsync(
        string tenantId, string email, CancellationToken cancellationToken = default)
        => QuerySingleAsync(
            "SELECT data FROM lari_user_accounts WHERE tenant_id = $1 AND email = $2",
            [tenantId, email], cancellationToken);

    /// <inheritdoc />
    /// <remarks>Matches the stored <c>user_name</c> column exactly (case-sensitive).</remarks>
    public ValueTask<UserAccessAccount?> GetByUserNameAsync(
        string tenantId, string userName, CancellationToken cancellationToken = default)
        => QuerySingleAsync(
            "SELECT data FROM lari_user_accounts WHERE tenant_id = $1 AND user_name = $2",
            [tenantId, userName], cancellationToken);

    /// <inheritdoc />
    /// <remarks>Loads every account of the tenant and filters in memory by provider and subject, since external sign-in is infrequent.</remarks>
    public async ValueTask<UserAccessAccount?> GetByExternalLoginAsync(
        string tenantId,
        string provider,
        string subject,
        CancellationToken cancellationToken = default)
    {
        // Client-side filter over the tenant's accounts rather than a JSONB
        // containment query — external sign-in is comparatively rare (OAuth
        // login), so this trades a little throughput for a much simpler,
        // obviously-correct query given the proportional scope of N4.
        var accounts = await ListAccountsAsync(tenantId, cancellationToken);
        return accounts.FirstOrDefault(account =>
            account.ExternalLogins.Any(login =>
                login.Provider == provider && login.Subject == subject));
    }

    /// <inheritdoc />
    /// <remarks>Loads every account of the tenant and returns the profiles ordered by display name, ignoring case.</remarks>
    public async ValueTask<IReadOnlyList<UserAccessProfile>> ListProfilesAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        var accounts = await ListAccountsAsync(tenantId, cancellationToken);
        return accounts
            .Select(account => account.Profile)
            .OrderBy(profile => profile.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <inheritdoc />
    /// <remarks>An upsert on <c>(tenant_id, user_id)</c> that rewrites the email, user name and the whole account JSON; an empty user name is stored as <c>NULL</c>.</remarks>
    public async ValueTask UpsertAsync(
        UserAccessAccount account, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_user_accounts (tenant_id, user_id, email, user_name, data)
            VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (tenant_id, user_id)
            DO UPDATE SET email = EXCLUDED.email, user_name = EXCLUDED.user_name, data = EXCLUDED.data
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = account.Profile.TenantId },
                new() { Value = account.Profile.UserId },
                new() { Value = account.Profile.Email },
                new() { Value = string.IsNullOrEmpty(account.Profile.UserName) ? (object)DBNull.Value : account.Profile.UserName },
                JsonbParameter(Serialize(account))
            }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Rewrites only <c>Profile.IsActive</c> and <c>Profile.UpdatedAt</c> inside the JSON (<c>jsonb_set</c>), leaving the rest of the account untouched.</remarks>
    public async ValueTask<bool> SetActiveAsync(
        string tenantId,
        string userId,
        bool isActive,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        // jsonb_set on the two fields only: the password hash, the MFA material and the external logins in the document are untouched, so
        // a concurrent write of those is never overwritten. The stamp is written in the round-trip format System.Text.Json reads back.
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_user_accounts
            SET data = jsonb_set(jsonb_set(data, '{Profile,IsActive}', to_jsonb($3::boolean)), '{Profile,UpdatedAt}', to_jsonb($4::text))
            WHERE tenant_id = $1 AND user_id = $2
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = tenantId },
                new() { Value = userId },
                new() { Value = isActive },
                new() { Value = updatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture) }
            }
        };

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM lari_user_accounts WHERE tenant_id = $1 AND user_id = $2", connection)
        {
            Parameters = { new() { Value = tenantId }, new() { Value = userId } }
        };

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private async Task<List<UserAccessAccount>> ListAccountsAsync(
        string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_user_accounts WHERE tenant_id = $1", connection)
        {
            Parameters = { new() { Value = tenantId } }
        };

        var results = new List<UserAccessAccount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Deserialize<UserAccessAccount>(reader.GetString(0)));
        }

        return results;
    }

    private async ValueTask<UserAccessAccount?> QuerySingleAsync(
        string sql, object[] parameters, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return Deserialize<UserAccessAccount>(reader.GetString(0));
    }
}
