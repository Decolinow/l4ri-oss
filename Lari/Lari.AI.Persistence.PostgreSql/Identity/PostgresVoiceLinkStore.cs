using Lari.AI.Core.Voice.Links;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>Durable <see cref="IVoiceLinkStore"/> (tables <c>lari_voice_links</c> and <c>lari_voice_link_codes</c>). Only hashes are stored.</summary>
public sealed class PostgresVoiceLinkStore : PostgresStoreBase, IVoiceLinkStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_voice_links (
            tenant_id TEXT NOT NULL,
            person_key TEXT NOT NULL,
            id UUID NOT NULL,
            user_id TEXT NOT NULL,
            linked_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, person_key)
        );
        CREATE INDEX IF NOT EXISTS ix_lari_voice_links_user ON lari_voice_links (tenant_id, user_id);
        CREATE TABLE IF NOT EXISTS lari_voice_link_codes (
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            code_hash TEXT NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL,
            attempts INTEGER NOT NULL,
            PRIMARY KEY (tenant_id, user_id),
            UNIQUE (tenant_id, code_hash)
        );
        """;

    /// <summary>Creates the store over the given data source; the tables are created on first use.</summary>
    public PostgresVoiceLinkStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    public async ValueTask<bool> SaveCodeAsync(VoiceLinkCode code, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_voice_link_codes (tenant_id, user_id, code_hash, expires_at, attempts) "
            + "VALUES (@tenant, @user, @code, @expires, @attempts) ON CONFLICT (tenant_id, user_id) DO UPDATE SET "
            + "code_hash = EXCLUDED.code_hash, expires_at = EXCLUDED.expires_at, attempts = EXCLUDED.attempts",
            connection);
        command.Parameters.AddWithValue("tenant", code.TenantId);
        command.Parameters.AddWithValue("user", code.UserId);
        command.Parameters.AddWithValue("code", code.CodeHash);
        command.Parameters.Add(PostgresSql.Timestamp("expires", code.ExpiresAt));
        command.Parameters.AddWithValue("attempts", code.Attempts);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask<VoiceLinkCode?> RedeemCodeAsync(
        string tenantId, string codeHash, int maxAttempts, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // Counted before it is compared, so concurrent guesses cannot get more tries than the limit.
        await using (var count = new NpgsqlCommand(
            "UPDATE lari_voice_link_codes SET attempts = attempts + 1 WHERE tenant_id = @tenant", connection))
        {
            count.Parameters.AddWithValue("tenant", tenantId);
            await count.ExecuteNonQueryAsync(cancellationToken);
        }

        VoiceLinkCode? found = null;
        await using (var take = new NpgsqlCommand(
            "DELETE FROM lari_voice_link_codes WHERE tenant_id = @tenant AND code_hash = @code AND expires_at > @now "
            + "AND attempts <= @max RETURNING user_id, expires_at, attempts",
            connection))
        {
            take.Parameters.AddWithValue("tenant", tenantId);
            take.Parameters.AddWithValue("code", codeHash);
            take.Parameters.Add(PostgresSql.Timestamp("now", now));
            take.Parameters.AddWithValue("max", maxAttempts);
            await using var reader = await take.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                found = new VoiceLinkCode(
                    tenantId, reader.GetString(0), codeHash, PostgresSql.ReadTimestamp(reader, 1), reader.GetInt32(2));
            }
        }

        await using var drop = new NpgsqlCommand(
            "DELETE FROM lari_voice_link_codes WHERE tenant_id = @tenant AND (attempts >= @max OR expires_at <= @now)", connection);
        drop.Parameters.AddWithValue("tenant", tenantId);
        drop.Parameters.AddWithValue("max", maxAttempts);
        drop.Parameters.Add(PostgresSql.Timestamp("now", now));
        await drop.ExecuteNonQueryAsync(cancellationToken);
        return found;
    }

    /// <inheritdoc />
    public async ValueTask SaveLinkAsync(VoiceLink link, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_voice_links (tenant_id, person_key, id, user_id, linked_at) VALUES (@tenant, @person, @id, @user, @linked) "
            + "ON CONFLICT (tenant_id, person_key) DO UPDATE SET id = EXCLUDED.id, user_id = EXCLUDED.user_id, linked_at = EXCLUDED.linked_at",
            connection);
        command.Parameters.AddWithValue("tenant", link.TenantId);
        command.Parameters.AddWithValue("person", link.PersonKey);
        command.Parameters.AddWithValue("id", link.Id);
        command.Parameters.AddWithValue("user", link.UserId);
        command.Parameters.Add(PostgresSql.Timestamp("linked", link.LinkedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<VoiceLink?> FindAsync(string tenantId, string personKey, CancellationToken cancellationToken = default)
        => (await ReadAsync(tenantId, "person_key", personKey, cancellationToken)).FirstOrDefault();

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<VoiceLink>> ListAsync(
        string tenantId, string userId, CancellationToken cancellationToken = default)
        => await ReadAsync(tenantId, "user_id", userId, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string tenantId, string userId, Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_voice_links WHERE tenant_id = @tenant AND user_id = @user AND id = @id", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    // The column is one of two constants of this class, never input.
    private async ValueTask<IReadOnlyList<VoiceLink>> ReadAsync(
        string tenantId, string column, string value, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT id, user_id, person_key, linked_at FROM lari_voice_links WHERE tenant_id = @tenant AND {column} = @value",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("value", value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var links = new List<VoiceLink>();
        while (await reader.ReadAsync(cancellationToken))
        {
            links.Add(new VoiceLink(
                reader.GetGuid(0), tenantId, reader.GetString(1), reader.GetString(2), PostgresSql.ReadTimestamp(reader, 3)));
        }

        return links;
    }
}
