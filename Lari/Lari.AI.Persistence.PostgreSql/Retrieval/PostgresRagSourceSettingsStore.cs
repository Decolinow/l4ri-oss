using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Retrieval;

/// <summary>
/// PostgreSQL <see cref="IRagSourceSettingsStore"/> over <c>lari_rag_source_settings</c> (one row per tenant that saved the
/// switch) and <c>lari_rag_reference_only_documents</c> (one row per reference-only document). Tenant ids are normalized with
/// <c>Trim().ToLowerInvariant()</c>.
/// </summary>
public sealed class PostgresRagSourceSettingsStore : PostgresStoreBase, IRagSourceSettingsStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_rag_source_settings (
            tenant_id TEXT PRIMARY KEY,
            allow_download BOOLEAN NOT NULL
        );
        CREATE TABLE IF NOT EXISTS lari_rag_reference_only_documents (
            tenant_id TEXT NOT NULL,
            document_id UUID NOT NULL,
            PRIMARY KEY (tenant_id, document_id)
        );
        """;

    /// <summary>Creates the store over the given data source; the tables are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresRagSourceSettingsStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    public async ValueTask<bool> GetAllowDownloadAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var tenant = Key(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT allow_download FROM lari_rag_source_settings WHERE tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("tenant", tenant);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <inheritdoc />
    public async ValueTask SetAllowDownloadAsync(string tenantId, bool allowDownload, CancellationToken cancellationToken = default)
    {
        var tenant = Key(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_rag_source_settings (tenant_id, allow_download) VALUES (@tenant, @allow)
            ON CONFLICT (tenant_id) DO UPDATE SET allow_download = EXCLUDED.allow_download
            """,
            connection);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("allow", allowDownload);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlySet<Guid>> GetReferenceOnlyAsync(
        string tenantId,
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var tenant = Key(tenantId);
        var result = new HashSet<Guid>();
        if (documentIds.Count == 0)
        {
            return result;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT document_id FROM lari_rag_reference_only_documents WHERE tenant_id = @tenant AND document_id = ANY(@ids)",
            connection);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("ids", documentIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetGuid(0));
        }

        return result;
    }

    /// <inheritdoc />
    public async ValueTask SetReferenceOnlyAsync(
        string tenantId,
        Guid documentId,
        bool referenceOnly,
        CancellationToken cancellationToken = default)
    {
        var tenant = Key(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            referenceOnly
                ? "INSERT INTO lari_rag_reference_only_documents (tenant_id, document_id) VALUES (@tenant, @id) ON CONFLICT DO NOTHING"
                : "DELETE FROM lari_rag_reference_only_documents WHERE tenant_id = @tenant AND document_id = @id",
            connection);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("id", documentId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Key(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return tenantId.Trim().ToLowerInvariant();
    }
}
