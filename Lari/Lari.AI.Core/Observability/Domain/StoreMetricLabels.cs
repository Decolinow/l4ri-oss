namespace Lari.AI.Core.Observability.Domain;

/// <summary>
/// Folds what a store call touches into the fixed label vocabularies of <see cref="StoreMetrics"/>: a MongoDB command name into
/// <see cref="MongoCommands"/>, a SQL statement into <see cref="SqlCommands"/> by its first keyword, and a collection or table name into one
/// of <see cref="Groups"/> through a fixed map. A name outside the map is <c>other</c>, so a collection created by a tenant or a module can
/// never add a series.
/// </summary>
public static class StoreMetricLabels
{
    /// <summary>The label value for anything outside the fixed vocabularies.</summary>
    public const string Other = "other";

    /// <summary>The MongoDB command vocabulary.</summary>
    public static readonly IReadOnlyList<string> MongoCommands =
        ["find", "insert", "update", "delete", "aggregate", "count", "findAndModify", "getMore", Other];

    /// <summary>The SQL command vocabulary (the first keyword of the statement).</summary>
    public static readonly IReadOnlyList<string> SqlCommands = ["select", "insert", "update", "delete", Other];

    /// <summary>The Qdrant command vocabulary (<see cref="StoreMetrics.StoreQdrant"/>); every Qdrant collection is in the <c>retrieval</c> group.</summary>
    public static readonly IReadOnlyList<string> QdrantCommands = ["search", "upsert", "delete", "get", "collection"];

    /// <summary>The Neo4j command vocabulary (<see cref="StoreMetrics.StoreNeo4j"/>): a read transaction, a write transaction, or a query run on a session; the group is <c>retrieval</c>.</summary>
    public static readonly IReadOnlyList<string> Neo4jCommands = ["read", "write", "run"];

    /// <summary>The collection groups.</summary>
    public static readonly IReadOnlyList<string> Groups =
        ["billing", "conversations", "runs", "identity", "retrieval", "memory", "modules", Other];

    // Keys are collection and table names without the "lari_" prefix of the PostgreSQL tables and of a few MongoDB collections.
    private static readonly Dictionary<string, string> GroupByName = BuildGroups();

    private static Dictionary<string, string> BuildGroups()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string group, params string[] names)
        {
            foreach (var name in names)
            {
                map[name] = group;
            }
        }

        Add("billing", "budgets", "embedding_usage", "generation_usage", "embedding_pricing_overrides", "usage_rollups", "usage_rollup_days", "usage_rollup_parts",
            "usage_rollup_state", "usage_export_days", "usage_export_status");
        Add("conversations", "chat_messages", "chat_sessions", "chat_message_counters");
        Add("runs", "agent_runs", "agent_run_events", "run_checkpoints", "run_steps", "run_step_idempotency", "run_artifacts", "cli_approvals",
            "cli_sessions", "background_actions", "background_action_gates", "problem_reports");
        Add("identity", "access_profiles", "user_accounts", "authentication_sessions", "external_sign_in_codes", "login_attempts", "tenants",
            "tenant_memberships", "user_preferences", "secrets", "security_audit_log");
        Add("retrieval", "rag_collections", "rag_documents", "rag_document_contents", "rag_cleanup_tasks", "rag_policies",
            "rag_source_settings", "rag_reference_only_documents");
        Add("memory", "memories", "memory_policies", "memory_governance_policies", "memory_audit_log", "memory_policy_templates",
            "memory_ranking_policies");
        Add("modules", "module_enablement", "module_config", "capability_backend_bindings", "api_tools", "mcp_servers", "mcp_server_tools",
            "storage_preferences", "system_settings", "global_system_settings", "runbooks");
        return map;
    }

    /// <summary>The group of a MongoDB collection or PostgreSQL table; <c>other</c> for a name that is not in the map.</summary>
    public static string Group(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return Other;
        }

        var key = name.StartsWith("lari_", StringComparison.OrdinalIgnoreCase) ? name[5..] : name;
        return GroupByName.TryGetValue(key, out var group) ? group : Other;
    }

    /// <summary>The label of a MongoDB command name (<c>find</c>, <c>insert</c>, ...); <c>other</c> for any command outside the vocabulary.</summary>
    public static string MongoCommand(string? commandName)
    {
        if (commandName is null)
        {
            return Other;
        }

        foreach (var known in MongoCommands)
        {
            if (known != Other && string.Equals(known, commandName, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        return Other;
    }

    /// <summary>The label of a SQL statement from its first keyword (<c>select</c>, <c>insert</c>, <c>update</c>, <c>delete</c>; a leading <c>WITH</c> or anything else is <c>other</c>).</summary>
    public static string SqlCommand(string? sql)
    {
        var word = FirstWord(sql, 0, out _);
        return word.ToLowerInvariant() switch
        {
            "select" => "select",
            "insert" => "insert",
            "update" => "update",
            "delete" => "delete",
            _ => Other
        };
    }

    /// <summary>
    /// The group of the table a SQL statement touches: the identifier after <c>FROM</c> (select and delete), <c>INTO</c> (insert) or
    /// <c>UPDATE</c>; <c>other</c> when none is found or it is not in the map. Only the first statement is read.
    /// </summary>
    public static string SqlGroup(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return Other;
        }

        var first = FirstWord(sql, 0, out var position);
        string? table = null;
        switch (first.ToLowerInvariant())
        {
            case "update":
                table = FirstWord(sql, position, out _);
                break;
            case "insert":
                table = AfterKeyword(sql, "into");
                break;
            default:
                table = AfterKeyword(sql, "from");
                break;
        }

        return Group(table?.Trim('"'));
    }

    private static string? AfterKeyword(string sql, string keyword)
    {
        var position = 0;
        while (position < sql.Length)
        {
            var word = FirstWord(sql, position, out var next);
            if (word.Length == 0)
            {
                return null;
            }

            if (string.Equals(word, keyword, StringComparison.OrdinalIgnoreCase))
            {
                var table = FirstWord(sql, next, out _);
                return table.Length == 0 ? null : table;
            }

            position = next;
        }

        return null;
    }

    // Reads the next token (letters, digits, underscore, double quote) from position; skips anything else before it.
    private static string FirstWord(string? sql, int start, out int next)
    {
        next = sql?.Length ?? 0;
        if (sql is null)
        {
            return string.Empty;
        }

        var i = start;
        while (i < sql.Length && !IsWordCharacter(sql[i]))
        {
            i++;
        }

        var begin = i;
        while (i < sql.Length && IsWordCharacter(sql[i]))
        {
            i++;
        }

        next = i;
        return sql[begin..i];
    }

    private static bool IsWordCharacter(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '"';
}
