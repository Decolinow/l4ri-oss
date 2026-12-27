using System.Text.RegularExpressions;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Memory;

/// <summary>
/// Durable full-text <see cref="IMemoryBackend"/> on PostgreSQL (<c>tsvector</c> + GIN). A query matches memories containing ANY of its
/// terms and ranks them by relevance, like the Mongo <c>$text</c> backend; (tenant, user) is always part of the filter, so a search can
/// never read another user's memory. The language comes from <c>Memory:FullText:Language</c>: <c>simple</c> (the default) keeps matching
/// language-neutral; <c>english</c> and <c>portuguese</c> use a text search configuration of this package that folds accents (extension
/// <c>unaccent</c>), stems and drops stop words. See <see cref="PostgresMemoryTextSearch"/>.
/// </summary>
public sealed partial class PostgresFullTextMemoryBackend : PostgresStoreBase, IMemoryBackend, IExpirableMemoryBackend, IDurableMemoryComponent
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_memories (
            id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            session_id TEXT NULL,
            content TEXT NOT NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_memories_owner ON lari_memories (tenant_id, user_id);
        ALTER TABLE lari_memories ADD COLUMN IF NOT EXISTS created_at TIMESTAMPTZ NULL;
        UPDATE lari_memories SET created_at = (data->>'CreatedAt')::timestamptz WHERE created_at IS NULL;
        CREATE INDEX IF NOT EXISTS ix_lari_memories_expiry ON lari_memories (tenant_id, created_at);
        ALTER TABLE lari_memories ADD COLUMN IF NOT EXISTS content_key TEXT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_memories_owner_content ON lari_memories (tenant_id, user_id, content_key) WHERE content_key IS NOT NULL;
        ALTER TABLE lari_memories ADD COLUMN IF NOT EXISTS agent_scope TEXT NULL;
        """;

    /// <inheritdoc />
    public bool SupportsAgentScope => true;

    /// <inheritdoc />
    /// <remarks>Always <c>fulltext</c>.</remarks>
    public string BackendName => "fulltext";

    /// <inheritdoc />
    /// <remarks>Always <c>PostgreSQL full-text memory</c>.</remarks>
    public string DurableComponentName => "PostgreSQL full-text memory";

    /// <inheritdoc />
    /// <remarks>Always <c>null</c>: this tier is built into the PostgreSQL module and needs no other module.</remarks>
    public ModuleCategory? RequiredCategory => null;

    private readonly MemoryFullTextLanguage _language;
    private readonly SemaphoreSlim _languageLock = new(1, 1);
    private volatile bool _languageEnsured;

    /// <summary>Creates the backend over the given data source; the <c>lari_memories</c> table and its indexes are created on first use, the text search setup on the first write or search.</summary>
    /// <param name="dataSource">The Npgsql data source the backend opens its connections from.</param>
    /// <param name="options">The language of the tier (<c>Memory:FullText:Language</c>); null is <c>simple</c>.</param>
    public PostgresFullTextMemoryBackend(NpgsqlDataSource dataSource, MemoryFullTextOptions? options = null) : base(dataSource, CreateTableSql)
    {
        _language = options?.ParsedLanguage ?? MemoryFullTextLanguage.Simple;
    }

    /// <summary>
    /// The store connection, after the table and the text search setup of the configured language exist. Only the writes and the search need
    /// the setup (the configuration and the index); delete, read-by-id, exists and the retention listing use <c>OpenConnectionAsync</c>, so
    /// a refused <c>unaccent</c> extension or text search configuration never blocks the erasure of a memory.
    /// </summary>
    private async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = await OpenConnectionAsync(cancellationToken);
        if (!_languageEnsured)
        {
            try
            {
                await EnsureLanguageAsync(connection, cancellationToken);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        return connection;
    }

    private async Task EnsureLanguageAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await _languageLock.WaitAsync(cancellationToken);
        try
        {
            if (_languageEnsured)
            {
                return;
            }

            if (PostgresMemoryTextSearch.NeedsUnaccent(_language))
            {
                await EnsureUnaccentExtensionAsync(connection, cancellationToken);
            }

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction))
            {
                gate.Parameters.AddWithValue("key", PostgresMemoryTextSearch.SetupLockKey);
                await gate.ExecuteNonQueryAsync(cancellationToken);
            }

            var setup = PostgresMemoryTextSearch.CreateConfigurationSql(_language) + "\n" + PostgresMemoryTextSearch.EnsureIndexSql(_language);
            await using (var command = new NpgsqlCommand(setup, connection, transaction))
            {
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            _languageEnsured = true;
        }
        finally
        {
            _languageLock.Release();
        }
    }

    private async Task EnsureUnaccentExtensionAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using (var probe = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'unaccent')", connection))
        {
            if ((bool)(await probe.ExecuteScalarAsync(cancellationToken))!)
            {
                return;
            }
        }

        try
        {
            await using var create = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS unaccent", connection);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            throw new InvalidOperationException(PostgresMemoryTextSearch.ExtensionRefusedMessage(_language, exception.MessageText), exception);
        }
    }

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (id) DO UPDATE</c> that only applies when the stored row has the same tenant and user. A new memory whose content the user already has is refused; an existing one edited to such a content is stored.</remarks>
    /// <exception cref="UnauthorizedAccessException">A memory with the same id belongs to another owner.</exception>
    /// <exception cref="DuplicateMemoryException">The user already has another memory with this content.</exception>
    public async Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
    {
        try
        {
            await WriteAsync(memory, MemoryContentKey.Compute(memory.Content, memory.AgentScope), cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == "23505" && exception.ConstraintName == "ux_lari_memories_owner_content")
        {
            if (await ExistsAsync(memory.TenantId, memory.UserId, memory.Id, cancellationToken) != true)
            {
                throw new DuplicateMemoryException(exception);
            }

            // An edit that makes two memories equal is the user's choice: it is stored outside the unique index.
            await WriteAsync(memory, contentKey: null, cancellationToken);
        }
    }

    private async Task WriteAsync(UserMemory memory, string? contentKey, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO lari_memories (id, tenant_id, user_id, session_id, content, data, created_at, content_key, agent_scope) VALUES (@id, @tenant, @user, @session, @content, @data, @created, @key, @scope) "
            + "ON CONFLICT (id) DO UPDATE SET session_id = EXCLUDED.session_id, content = EXCLUDED.content, data = EXCLUDED.data, created_at = EXCLUDED.created_at, content_key = EXCLUDED.content_key, agent_scope = EXCLUDED.agent_scope "
            + "WHERE lari_memories.tenant_id = EXCLUDED.tenant_id AND lari_memories.user_id = EXCLUDED.user_id",
            connection);
        command.Parameters.AddWithValue("id", memory.Id);
        command.Parameters.AddWithValue("tenant", memory.TenantId);
        command.Parameters.AddWithValue("user", memory.UserId);
        command.Parameters.AddWithValue("session", (object?)memory.SessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("content", memory.Content);
        command.Parameters.AddWithValue("created", memory.CreatedAt.UtcDateTime);
        command.Parameters.Add(PostgresSql.Param("key", NpgsqlTypes.NpgsqlDbType.Text, contentKey));
        command.Parameters.Add(PostgresSql.Param("scope", NpgsqlTypes.NpgsqlDbType.Text, memory.AgentScope));
        var data = JsonbParameter(Serialize(memory));
        data.ParameterName = "data";
        command.Parameters.Add(data);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new UnauthorizedAccessException("The memory belongs to another owner and cannot be overwritten.");
        }
    }

    /// <inheritdoc />
    /// <remarks>Ranks with PostgreSQL full-text search in the configured language over an OR query built from the words of <paramref name="query"/>; returns an empty list when the query has no usable word. The limit is clamped to 1 and <c>MemoryRetrievalLimits.MaxTopKPerBackend</c>, and the score is the rank normalized to [0, 1).</remarks>
    /// <exception cref="InvalidOperationException">The text search setup (the <c>unaccent</c> extension or configuration) was refused by the database.</exception>
    public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
        => SearchVisibleAsync(tenantId, userId, query, sessionId, limit, agentScope: null, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemorySearchResult>> SearchVisibleAsync(
        string tenantId, string userId, string query, string? sessionId, int limit, string? agentScope, CancellationToken cancellationToken = default)
    {
        var tsQuery = BuildOrQuery(query);
        if (tsQuery is null) return [];

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(PostgresMemoryTextSearch.SearchSql(_language), connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("query", tsQuery);
        command.Parameters.AddWithValue("session", string.IsNullOrWhiteSpace(sessionId) ? DBNull.Value : sessionId);
        command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, MemoryRetrievalLimits.MaxTopKPerBackend));
        command.Parameters.Add(PostgresSql.Param("scope", NpgsqlTypes.NpgsqlDbType.Text, agentScope));

        var memories = new List<(UserMemory Memory, double Score)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) memories.Add((Deserialize<UserMemory>(reader.GetString(0)), reader.GetFloat(1)));

        // Flag 32 makes PostgreSQL normalise the rank to [0, 1) (rank / (rank + 1)), so the score is comparable with other tiers.
        return memories
            .Select(entry => new MemorySearchResult(
                entry.Memory.Id, entry.Memory.Content, entry.Score, entry.Memory.SessionId, entry.Memory.Category,
                entry.Memory.Importance, entry.Memory.Reason, entry.Memory.CreatedAt, null)
            {
                AgentScope = entry.Memory.AgentScope
            })
            .ToArray();
    }

    /// <inheritdoc />
    /// <remarks>Deletes by id, tenant and user; does not need the text search setup.</remarks>
    public async Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_memories WHERE id = @id AND tenant_id = @tenant AND user_id = @user", connection);
        command.Parameters.AddWithValue("id", memoryId);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async Task<int> DeleteAllForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_memories WHERE tenant_id = @tenant AND user_id = @user", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Looks up by id, tenant and user; does not need the text search setup.</remarks>
    public async Task<UserMemory?> GetAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_memories WHERE id = @id AND tenant_id = @tenant AND user_id = @user", connection);
        command.Parameters.AddWithValue("id", memoryId);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        var data = await command.ExecuteScalarAsync(cancellationToken);
        return data is string json ? Deserialize<UserMemory>(json) : null;
    }

    /// <inheritdoc />
    /// <remarks>Compares the content with its whitespace runs collapsed, lower-cased, over the user's own memories.</remarks>
    public Task<UserMemory?> FindByContentAsync(
        string tenantId, string userId, string content, CancellationToken cancellationToken = default)
        => FindVisibleByContentAsync(tenantId, userId, content, agentScope: null, cancellationToken);

    /// <inheritdoc />
    public async Task<UserMemory?> FindVisibleByContentAsync(
        string tenantId, string userId, string content, string? agentScope, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_memories WHERE tenant_id = @tenant AND user_id = @user "
            + "AND (agent_scope IS NULL OR agent_scope = @scope) "
            + @"AND lower(btrim(regexp_replace(content, '\s+', ' ', 'g'))) = lower(@content) ORDER BY created_at DESC LIMIT 1",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("content", string.Join(' ', content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        command.Parameters.Add(PostgresSql.Param("scope", NpgsqlTypes.NpgsqlDbType.Text, agentScope));
        var data = await command.ExecuteScalarAsync(cancellationToken);
        return data is string json ? Deserialize<UserMemory>(json) : null;
    }

    /// <inheritdoc />
    /// <remarks>Always answers <c>true</c> or <c>false</c>, never <c>null</c>.</remarks>
    public async Task<bool?> ExistsAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM lari_memories WHERE id = @id AND tenant_id = @tenant AND user_id = @user)", connection);
        command.Parameters.AddWithValue("id", memoryId);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("user", userId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <inheritdoc />
    /// <remarks>Memories of the tenant created before <paramref name="olderThan"/>, oldest first (then by id); a negative <paramref name="limit"/> counts as 0.</remarks>
    public async Task<IReadOnlyList<ExpiredMemoryRef>> ListExpiredAsync(
        string tenantId, DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT tenant_id, user_id, id FROM lari_memories WHERE tenant_id = @tenant AND created_at < @cutoff ORDER BY created_at, id LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("cutoff", olderThan.UtcDateTime);
        command.Parameters.AddWithValue("limit", Math.Max(limit, 0));
        var expired = new List<ExpiredMemoryRef>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            expired.Add(new ExpiredMemoryRef(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return expired;
    }

    /// <summary>Turns free text into a <c>to_tsquery</c> expression of its word tokens joined by OR; null when there is no token.</summary>
    internal static string? BuildOrQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var tokens = Token().Matches(query).Select(match => match.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray();
        return tokens.Length == 0 ? null : string.Join(" | ", tokens);
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Token();
}
