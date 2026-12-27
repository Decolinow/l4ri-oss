using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Persistence.PostgreSql.Memory;

/// <summary>
/// The text search configuration and the SQL of the full-text memory tier for one <see cref="MemoryFullTextLanguage"/>.
/// <c>simple</c> uses the built-in <c>simple</c> configuration (no stemming, no stop words, no accent folding). <c>english</c> and
/// <c>portuguese</c> use a configuration of this package (<c>lari_en</c>, <c>lari_pt</c>): a copy of the built-in configuration whose word
/// mappings run through <c>unaccent</c> first, so <c>acao</c> finds <c>ação</c>. The built-in <c>unaccent()</c> function is not
/// <c>IMMUTABLE</c> and cannot be used in an index, but a configuration that maps the tokens through the <c>unaccent</c> dictionary can.
/// The names are fixed by the language and never come from a request, so they are safe to put in the SQL text.
/// </summary>
internal static class PostgresMemoryTextSearch
{
    public const string IndexName = "ix_lari_memories_fts";

    /// <summary>Held while the language setup of every replica runs, one at a time (not the schema lock of the store base).</summary>
    public const long SetupLockKey = 7_204_061_330_002L;

    public static string Configuration(MemoryFullTextLanguage language) => language switch
    {
        MemoryFullTextLanguage.English => "lari_en",
        MemoryFullTextLanguage.Portuguese => "lari_pt",
        _ => "simple"
    };

    /// <summary>The stemming dictionary a configuration of this package copies and extends.</summary>
    public static string BuiltInConfiguration(MemoryFullTextLanguage language) => language switch
    {
        MemoryFullTextLanguage.English => "english",
        MemoryFullTextLanguage.Portuguese => "portuguese",
        _ => "simple"
    };

    public static bool NeedsUnaccent(MemoryFullTextLanguage language) => language != MemoryFullTextLanguage.Simple;

    /// <summary>The <c>tsvector</c> expression of the index and of the query; the two must be the same text for the index to be used.</summary>
    public static string VectorExpression(MemoryFullTextLanguage language) => $"to_tsvector('{Configuration(language)}'::regconfig, content)";

    public static string QueryExpression(MemoryFullTextLanguage language) => $"to_tsquery('{Configuration(language)}'::regconfig, @query)";

    /// <summary>The search statement of the tier for the language: matches any term and ranks by <c>ts_rank</c> normalised to [0, 1).</summary>
    public static string SearchSql(MemoryFullTextLanguage language) => $"""
        SELECT data, ts_rank({VectorExpression(language)}, {QueryExpression(language)}, 32) AS score FROM lari_memories
        WHERE tenant_id = @tenant AND user_id = @user
          AND {VectorExpression(language)} @@ {QueryExpression(language)}
          AND (@session::text IS NULL OR session_id = @session::text)
          AND (agent_scope IS NULL OR agent_scope = @scope::text)
        ORDER BY score DESC, id
        LIMIT @limit
        """;

    /// <summary>Creates the text search configuration of the language when it is not there yet (idempotent). Empty for <c>simple</c>.</summary>
    public static string CreateConfigurationSql(MemoryFullTextLanguage language)
    {
        if (!NeedsUnaccent(language))
        {
            return string.Empty;
        }

        var name = Configuration(language);
        var builtIn = BuiltInConfiguration(language);
        return $$"""
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_ts_config WHERE cfgname = '{{name}}' AND pg_ts_config_is_visible(oid)) THEN
                    CREATE TEXT SEARCH CONFIGURATION {{name}} (COPY = {{builtIn}});
                    ALTER TEXT SEARCH CONFIGURATION {{name}} ALTER MAPPING FOR hword, hword_part, word WITH unaccent, {{builtIn}}_stem;
                END IF;
            END
            $$;
            """;
    }

    /// <summary>
    /// Makes the GIN index the one of the configured language: creates it when it is missing, and drops and recreates it when the index
    /// of that name was built for another configuration (the language setting changed). Idempotent; the table is locked against writes
    /// while an index is rebuilt.
    /// </summary>
    public static string EnsureIndexSql(MemoryFullTextLanguage language)
    {
        var name = Configuration(language);
        return $$"""
            DO $$
            DECLARE
                existing text;
            BEGIN
                SELECT indexdef INTO existing FROM pg_indexes
                WHERE schemaname = current_schema() AND tablename = 'lari_memories' AND indexname = '{{IndexName}}';
                IF existing IS NOT NULL AND position('{{name}}' IN existing) = 0 THEN
                    DROP INDEX {{IndexName}};
                    existing := NULL;
                END IF;
                IF existing IS NULL THEN
                    CREATE INDEX {{IndexName}} ON lari_memories USING GIN ({{VectorExpression(language)}});
                END IF;
            END
            $$;
            """;
    }

    /// <summary>The message of the error raised when the database refuses <c>CREATE EXTENSION unaccent</c>.</summary>
    public static string ExtensionRefusedMessage(MemoryFullTextLanguage language, string? reason)
        => $"{MemoryFullTextOptions.LanguageKey} is '{language.ToString().ToLowerInvariant()}', which needs the PostgreSQL extension 'unaccent', and the database refused "
            + "CREATE EXTENSION unaccent" + (string.IsNullOrWhiteSpace(reason) ? "." : $" ({reason}).")
            + " Ask a database administrator to run CREATE EXTENSION unaccent; in this database (the extension ships with the PostgreSQL contrib "
            + $"packages), or set {MemoryFullTextOptions.LanguageKey} to 'simple'.";
}
