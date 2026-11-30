using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Conversations;

/// <summary>
/// Durable <see cref="ILargeInputQuotaStore"/> in <c>lari_chat_input_usage</c>, one row per session. A reservation is one transaction that
/// starts with a transaction-scoped advisory lock on the user (<c>pg_advisory_xact_lock(hashtextextended(tenant || ':' || user, 2))</c>), reads
/// the session's row, sums the user's bytes with one indexed query and upserts the session row when no cap is reached. Every writer of a
/// user's rows takes the same lock, so two replicas cannot both pass a cap, and the user's total is always the sum of its rows.
/// </summary>
public sealed class PostgresLargeInputQuotaStore : PostgresStoreBase, ILargeInputQuotaStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_chat_input_usage (
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            session_id TEXT NOT NULL,
            files INT NOT NULL DEFAULT 0,
            bytes BIGINT NOT NULL DEFAULT 0,
            PRIMARY KEY (tenant_id, user_id, session_id)
        );
        """;

    private const string LockSql = "SELECT pg_advisory_xact_lock(hashtextextended(@t || ':' || @u, 2))";

    /// <summary>Creates the store over the given data source; the <c>lari_chat_input_usage</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresLargeInputQuotaStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>
    /// Under the user's advisory lock, checks in order the files of the session, the bytes of the session and the bytes of the user (each including this
    /// file) against <paramref name="limits"/>; the first cap exceeded refuses the reservation and rolls back. Otherwise the session row is incremented by one file and <paramref name="bytes"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="limits"/> is <c>null</c>.</exception>
    public async ValueTask<LargeInputQuotaResult> TryReserveAsync(
        string tenantId, string userId, string sessionId, long bytes, LargeInputQuotaLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockUserAsync(connection, transaction, tenantId, userId, cancellationToken).ConfigureAwait(false);

        var files = 0;
        var sessionBytes = 0L;
        var userBytes = 0L;
        await using (var read = new NpgsqlCommand(
            "SELECT session_id, files, bytes FROM lari_chat_input_usage WHERE tenant_id = @t AND user_id = @u", connection, transaction))
        {
            read.Parameters.AddWithValue("t", tenantId);
            read.Parameters.AddWithValue("u", userId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var rowBytes = reader.GetInt64(2);
                userBytes += rowBytes;
                if (string.Equals(reader.GetString(0), sessionId, StringComparison.Ordinal))
                {
                    files = reader.GetInt32(1);
                    sessionBytes = rowBytes;
                }
            }
        }

        LargeInputQuotaResult? refused = null;
        if (files + 1 > limits.MaxFilesPerSession)
            refused = LargeInputQuotaResult.Refused(LargeInputQuotaKeys.FilesPerSession, limits.MaxFilesPerSession, files);
        else if (sessionBytes + bytes > limits.MaxBytesPerSession)
            refused = LargeInputQuotaResult.Refused(LargeInputQuotaKeys.BytesPerSession, limits.MaxBytesPerSession, sessionBytes);
        else if (userBytes + bytes > limits.MaxBytesPerUser)
            refused = LargeInputQuotaResult.Refused(LargeInputQuotaKeys.BytesPerUser, limits.MaxBytesPerUser, userBytes);
        if (refused is not null)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return refused;
        }

        await using (var upsert = new NpgsqlCommand(
            "INSERT INTO lari_chat_input_usage (tenant_id, user_id, session_id, files, bytes) VALUES (@t, @u, @s, 1, @b) "
            + "ON CONFLICT (tenant_id, user_id, session_id) DO UPDATE SET files = lari_chat_input_usage.files + 1, bytes = lari_chat_input_usage.bytes + @b",
            connection,
            transaction))
        {
            upsert.Parameters.AddWithValue("t", tenantId);
            upsert.Parameters.AddWithValue("u", userId);
            upsert.Parameters.AddWithValue("s", sessionId);
            upsert.Parameters.AddWithValue("b", bytes);
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return LargeInputQuotaResult.Allowed;
    }

    /// <inheritdoc />
    /// <remarks>Decrements the session's file count by one and its bytes by <paramref name="bytes"/>, never below zero, under the user's lock; an unknown session does nothing.</remarks>
    public async ValueTask ReleaseAsync(string tenantId, string userId, string sessionId, long bytes, CancellationToken cancellationToken = default)
        => await WriteAsync(
            tenantId,
            userId,
            "UPDATE lari_chat_input_usage SET files = greatest(0, files - 1), bytes = greatest(0, bytes - @b) WHERE tenant_id = @t AND user_id = @u AND session_id = @s",
            sessionId,
            bytes,
            files: 0,
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>Upserts the session row with the given counters (negative values are stored as 0), under the user's lock.</remarks>
    public async ValueTask SetSessionUsageAsync(
        string tenantId, string userId, string sessionId, int files, long bytes, CancellationToken cancellationToken = default)
        => await WriteAsync(
            tenantId,
            userId,
            "INSERT INTO lari_chat_input_usage (tenant_id, user_id, session_id, files, bytes) VALUES (@t, @u, @s, @f, @b) "
            + "ON CONFLICT (tenant_id, user_id, session_id) DO UPDATE SET files = @f, bytes = @b",
            sessionId,
            Math.Max(0L, bytes),
            Math.Max(0, files),
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>Deletes the session's counter row under the user's lock.</remarks>
    public async ValueTask DeleteSessionAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
        => await WriteAsync(
            tenantId,
            userId,
            "DELETE FROM lari_chat_input_usage WHERE tenant_id = @t AND user_id = @u AND session_id = @s",
            sessionId,
            bytes: 0,
            files: 0,
            cancellationToken).ConfigureAwait(false);

    /// <summary>One statement under the user's lock, so it never interleaves with a reservation of the same user.</summary>
    private async ValueTask WriteAsync(
        string tenantId, string userId, string sql, string sessionId, long bytes, int files, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockUserAsync(connection, transaction, tenantId, userId, cancellationToken).ConfigureAwait(false);
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("t", tenantId);
            command.Parameters.AddWithValue("u", userId);
            command.Parameters.AddWithValue("s", sessionId);
            if (sql.Contains("@b", StringComparison.Ordinal)) command.Parameters.AddWithValue("b", bytes);
            if (sql.Contains("@f", StringComparison.Ordinal)) command.Parameters.AddWithValue("f", files);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask LockUserAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string tenantId, string userId, CancellationToken cancellationToken)
    {
        await using var gate = new NpgsqlCommand(LockSql, connection, transaction);
        gate.Parameters.AddWithValue("t", tenantId);
        gate.Parameters.AddWithValue("u", userId);
        await gate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
