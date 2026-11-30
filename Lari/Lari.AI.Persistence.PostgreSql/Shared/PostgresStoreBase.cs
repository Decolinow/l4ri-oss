using Npgsql;
using NpgsqlTypes;
using System.Text.Json;

namespace Lari.AI.Persistence.PostgreSql.Shared;

/// <summary>
/// Shared plumbing for every Postgres-backed store in this package: each
/// record type is stored as a JSONB blob under a small set of indexed
/// lookup columns, rather than a fully normalized relational schema — the
/// point is proving core-storage contracts are
/// swappable across backends, not designing a production Postgres schema.
/// Schema creation is idempotent and lazy (first use, not constructor time,
/// since Npgsql's connection APIs are async-only) — safe for concurrent
/// callers via <see cref="SemaphoreSlim"/>-guarded double-checked init.
/// </summary>
public abstract class PostgresStoreBase
{
    /// <summary>
    /// Serializer options for the JSONB <c>data</c> columns: <see cref="JsonSerializerDefaults.General"/> with
    /// <c>AllowOutOfOrderMetadataProperties</c>, because JSONB does not preserve property order and a polymorphic type discriminator may
    /// not come first when a document is read back.
    /// </summary>
    protected static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        // JSONB does not preserve property order, so polymorphic type discriminators may not come first on read.
        AllowOutOfOrderMetadataProperties = true
    };

    // Fixed key of the schema creation lock; the tenant and user locks hash a string, so this number is reserved for this purpose.
    private const long SchemaLockKey = 7_204_061_330_001L;

    private readonly NpgsqlDataSource _dataSource;
    private readonly string _createTableSql;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private volatile bool _schemaEnsured;

    /// <summary>Stores the data source and the idempotent <c>CREATE TABLE IF NOT EXISTS</c> script that is run lazily before the first connection is handed out.</summary>
    /// <param name="dataSource">The Npgsql data source every connection of the store is opened from.</param>
    /// <param name="createTableSql">Idempotent DDL (tables, indexes, column additions) run once per store instance, inside a transaction guarded by a PostgreSQL advisory lock shared by all stores and replicas.</param>
    protected PostgresStoreBase(NpgsqlDataSource dataSource, string createTableSql)
    {
        _dataSource = dataSource;
        _createTableSql = createTableSql;
    }

    /// <summary>
    /// Ensures the schema exists (first call only, serialized by a semaphore plus a transaction-scoped advisory lock) and opens a new
    /// connection from the data source. The caller owns and must dispose the connection.
    /// </summary>
    /// <param name="cancellationToken">Cancels the schema creation and the connection open.</param>
    /// <returns>An open connection.</returns>
    protected async ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        return await _dataSource.OpenConnectionAsync(cancellationToken);
    }

    /// <summary>Serializes <paramref name="value"/> to JSON with <see cref="JsonOptions"/>.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="value">The value to serialize.</param>
    /// <returns>The JSON text to store in a JSONB column.</returns>
    protected static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    /// <summary>Deserializes JSON read from a JSONB column with <see cref="JsonOptions"/>; the null-forgiving operator means a JSON <c>null</c> is not guarded against.</summary>
    /// <typeparam name="T">The type to materialize.</typeparam>
    /// <param name="json">The JSON text.</param>
    /// <returns>The deserialized value.</returns>
    protected static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions)!;

    /// <summary>Creates a command parameter of type <c>jsonb</c> holding <paramref name="json"/>; the caller sets the name when the command uses named parameters.</summary>
    /// <param name="json">The JSON text.</param>
    /// <returns>The unnamed <c>jsonb</c> parameter.</returns>
    protected static NpgsqlParameter JsonbParameter(string json)
        => new() { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = json };

    private async ValueTask EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaEnsured)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_schemaEnsured)
            {
                return;
            }

            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            // CREATE TABLE IF NOT EXISTS is not safe against a second session creating the same table at the same moment (the
            // catalog reports a unique violation on pg_type): replicas that start together hit it. The transaction-scoped advisory
            // lock makes the schema creation of every store of every replica one at a time.
            await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction))
            {
                gate.Parameters.AddWithValue("key", SchemaLockKey);
                await gate.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var command = new NpgsqlCommand(_createTableSql, connection, transaction))
            {
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            _schemaEnsured = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }
}
