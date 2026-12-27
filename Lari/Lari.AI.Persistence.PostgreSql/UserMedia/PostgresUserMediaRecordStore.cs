using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.UserMedia;

/// <summary>
/// PostgreSQL-backed <see cref="IUserMediaRecordStore"/>: the records in <c>lari_user_media</c> (one row per media id) and the
/// sweeper lease in <c>lari_user_media_leases</c> (one row per lease name). Every owner-scoped read and write filters on tenant
/// and owner together with the id, so another user's record is simply not found. Dates are <c>timestamptz</c> and the state is
/// stored as text; ids compare with the <c>C</c> collation so the order matches the other adapters.
/// </summary>
public sealed class PostgresUserMediaRecordStore : PostgresStoreBase, IUserMediaRecordStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_user_media (
            media_id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            owner_user_id TEXT NOT NULL,
            storage_key TEXT NOT NULL,
            content_type TEXT NOT NULL,
            size_bytes BIGINT NOT NULL,
            sha256 TEXT NOT NULL,
            source TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL,
            state TEXT NOT NULL,
            session_id TEXT NULL,
            correlation_id TEXT NULL,
            width INTEGER NULL,
            height INTEGER NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_user_media_owner ON lari_user_media (tenant_id, owner_user_id, created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_user_media_correlation ON lari_user_media (tenant_id, owner_user_id, correlation_id);
        CREATE INDEX IF NOT EXISTS ix_lari_user_media_state_expires ON lari_user_media (state, expires_at, media_id);
        CREATE TABLE IF NOT EXISTS lari_user_media_leases (
            name TEXT PRIMARY KEY,
            holder TEXT NOT NULL,
            until_at TIMESTAMPTZ NOT NULL
        );
        """;

    private const string Columns =
        "media_id, tenant_id, owner_user_id, storage_key, content_type, size_bytes, sha256, source, created_at, expires_at, state, session_id, correlation_id, width, height";

    private const string Available = nameof(UserMediaState.Available);

    /// <summary>Creates the store over the given data source; the tables are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresUserMediaRecordStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc/>
    public async ValueTask InsertAsync(UserMediaRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"INSERT INTO lari_user_media ({Columns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)",
            connection);
        AddRecordParameters(command, record);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>One transaction takes the transaction-scoped advisory lock of the tenant and owner, counts the live usage and inserts, so the uploads of one owner are serialized across replicas; the lock is released by the commit or the rollback.</remarks>
    public async ValueTask<UserMediaQuotaInsert> InsertWithinQuotaAsync(
        UserMediaRecord record, int maxItems, long maxBytes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction)
        {
            Parameters = { new() { Value = record.TenantId + "\u001f" + record.OwnerUserId } }
        })
        {
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        UserMediaUsage usage;
        await using (var usageCommand = new NpgsqlCommand(
            """
            SELECT COUNT(*), COALESCE(SUM(size_bytes), 0)
            FROM lari_user_media
            WHERE tenant_id = $1 AND owner_user_id = $2 AND state = $3 AND expires_at > $4
            """,
            connection,
            transaction)
        {
            Parameters = { new() { Value = record.TenantId }, new() { Value = record.OwnerUserId }, new() { Value = Available }, Timestamp(now) }
        })
        {
            await using var reader = await usageCommand.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            usage = new UserMediaUsage((int)reader.GetInt64(0), reader.GetInt64(1));
        }

        var exceeded = UserMediaQuotaInsert.Check(usage, record.SizeBytes, maxItems, maxBytes);
        if (exceeded is null)
        {
            await using var insert = new NpgsqlCommand(
                $"INSERT INTO lari_user_media ({Columns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)",
                connection,
                transaction);
            AddRecordParameters(insert, record);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return UserMediaQuotaInsert.From(usage, exceeded);
    }

    /// <inheritdoc/>
    public async ValueTask<UserMediaRecord?> GetAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM lari_user_media WHERE media_id = $1 AND tenant_id = $2 AND owner_user_id = $3",
            connection)
        {
            Parameters = { new() { Value = mediaId }, new() { Value = tenantId }, new() { Value = ownerUserId } }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ReplaceAsync(UserMediaRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_user_media SET
                storage_key = $4, content_type = $5, size_bytes = $6, sha256 = $7, source = $8, created_at = $9, expires_at = $10,
                state = $11, session_id = $12, correlation_id = $13, width = $14, height = $15
            WHERE media_id = $1 AND tenant_id = $2 AND owner_user_id = $3
            """,
            connection);
        AddRecordParameters(command, record);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ReplaceIfStateAsync(UserMediaRecord record, UserMediaState expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_user_media SET
                storage_key = $4, content_type = $5, size_bytes = $6, sha256 = $7, source = $8, created_at = $9, expires_at = $10,
                state = $11, session_id = $12, correlation_id = $13, width = $14, height = $15
            WHERE media_id = $1 AND tenant_id = $2 AND owner_user_id = $3 AND state = $16
            """,
            connection);
        AddRecordParameters(command, record);
        command.Parameters.Add(new NpgsqlParameter { Value = expected.ToString() });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RemoveAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_user_media WHERE media_id = $1 AND tenant_id = $2 AND owner_user_id = $3",
            connection)
        {
            Parameters = { new() { Value = mediaId }, new() { Value = tenantId }, new() { Value = ownerUserId } }
        };

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<UserMediaRecord>> ListByOwnerAsync(string tenantId, string ownerUserId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM lari_user_media WHERE tenant_id = $1 AND owner_user_id = $2 ORDER BY created_at DESC, media_id COLLATE \"C\"",
            connection)
        {
            Parameters = { new() { Value = tenantId }, new() { Value = ownerUserId } }
        };

        return await ReadAllAsync(command, cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<UserMediaRecord>> ListByCorrelationAsync(
        string tenantId, string ownerUserId, string correlationId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM lari_user_media WHERE tenant_id = $1 AND owner_user_id = $2 AND correlation_id = $3 ORDER BY created_at DESC, media_id COLLATE \"C\"",
            connection)
        {
            Parameters = { new() { Value = tenantId }, new() { Value = ownerUserId }, new() { Value = correlationId } }
        };

        return await ReadAllAsync(command, cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<UserMediaUsage> GetUsageAsync(string tenantId, string ownerUserId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT COUNT(*), COALESCE(SUM(size_bytes), 0)
            FROM lari_user_media
            WHERE tenant_id = $1 AND owner_user_id = $2 AND state = $3 AND expires_at > $4
            """,
            connection)
        {
            Parameters = { new() { Value = tenantId }, new() { Value = ownerUserId }, new() { Value = Available }, Timestamp(now) }
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new UserMediaUsage((int)reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<UserMediaRecord>> ListDueAsync(DateTimeOffset now, int limit, UserMediaDueCursor? after = null, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return [];
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns} FROM lari_user_media
            WHERE state = $1 AND expires_at <= $2
              AND ($3::timestamptz IS NULL OR expires_at > $3 OR (expires_at = $3 AND media_id COLLATE "C" > $4))
            ORDER BY expires_at, media_id COLLATE "C"
            LIMIT $5
            """,
            connection)
        {
            Parameters =
            {
                new() { Value = Available },
                Timestamp(now),
                after is null ? new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = DBNull.Value } : Timestamp(after.ExpiresAt),
                new() { Value = after?.MediaId ?? string.Empty },
                new() { Value = limit }
            }
        };

        return await ReadAllAsync(command, cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<UserMediaRecord>> ListTombstonesAsync(DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return [];
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM lari_user_media WHERE state <> $1 AND expires_at <= $2 ORDER BY expires_at, media_id COLLATE \"C\" LIMIT $3",
            connection)
        {
            Parameters = { new() { Value = Available }, Timestamp(olderThan), new() { Value = limit } }
        };

        return await ReadAllAsync(command, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>One conditional upsert: the row is taken when the lease is expired or already held by <paramref name="holder"/>; a lease held by someone else makes the statement return no row.</remarks>
    public async ValueTask<bool> TryAcquireLeaseAsync(string name, string holder, DateTimeOffset now, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_user_media_leases (name, holder, until_at) VALUES ($1, $2, $3)
            ON CONFLICT (name) DO UPDATE SET holder = EXCLUDED.holder, until_at = EXCLUDED.until_at
            WHERE lari_user_media_leases.until_at <= $4 OR lari_user_media_leases.holder = EXCLUDED.holder
            RETURNING 1
            """,
            connection)
        {
            Parameters = { new() { Value = name }, new() { Value = holder }, Timestamp(now + duration), Timestamp(now) }
        };

        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <inheritdoc/>
    public async ValueTask ReleaseLeaseAsync(string name, string holder, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_user_media_leases WHERE name = $1 AND holder = $2",
            connection)
        {
            Parameters = { new() { Value = name }, new() { Value = holder } }
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static NpgsqlParameter Timestamp(DateTimeOffset value)
        => new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = value.ToUniversalTime() };

    private static object Nullable(string? value) => value is null ? DBNull.Value : value;

    private static object Nullable(int? value) => value is null ? DBNull.Value : value.Value;

    private static void AddRecordParameters(NpgsqlCommand command, UserMediaRecord record)
    {
        command.Parameters.Add(new NpgsqlParameter { Value = record.MediaId });
        command.Parameters.Add(new NpgsqlParameter { Value = record.TenantId });
        command.Parameters.Add(new NpgsqlParameter { Value = record.OwnerUserId });
        command.Parameters.Add(new NpgsqlParameter { Value = record.StorageKey });
        command.Parameters.Add(new NpgsqlParameter { Value = record.ContentType });
        command.Parameters.Add(new NpgsqlParameter { Value = record.SizeBytes });
        command.Parameters.Add(new NpgsqlParameter { Value = record.Sha256 });
        command.Parameters.Add(new NpgsqlParameter { Value = record.Source });
        command.Parameters.Add(Timestamp(record.CreatedAt));
        command.Parameters.Add(Timestamp(record.ExpiresAt));
        command.Parameters.Add(new NpgsqlParameter { Value = record.State.ToString() });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Nullable(record.SessionId) });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Nullable(record.CorrelationId) });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = Nullable(record.Width) });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = Nullable(record.Height) });
    }

    private static async Task<IReadOnlyList<UserMediaRecord>> ReadAllAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var results = new List<UserMediaRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(Read(reader));
        }

        return results;
    }

    private static UserMediaRecord Read(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetInt64(5),
        reader.GetString(6),
        reader.GetString(7),
        reader.GetFieldValue<DateTimeOffset>(8),
        reader.GetFieldValue<DateTimeOffset>(9),
        Enum.Parse<UserMediaState>(reader.GetString(10)),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.IsDBNull(13) ? null : reader.GetInt32(13),
        reader.IsDBNull(14) ? null : reader.GetInt32(14));
}
