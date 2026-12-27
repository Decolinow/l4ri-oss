using System.Globalization;
using System.Text;
using Lari.AI.Core.Runs.Domain;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Runs;

/// <summary>One bound parameter of a built statement: its name, value and (when the type cannot be inferred) its type.</summary>
internal sealed record RunSqlParameter(string Name, object Value, NpgsqlDbType? Type = null);

/// <summary>
/// The SQL of <see cref="PostgresRunStore.SearchAsync"/> as pure builders, so the text and the parameters can be pinned by offline tests (the
/// store runs against a database only in the Docker-backed contract tests). Every statement is led by the tenant; every value is a parameter.
/// </summary>
internal static class PostgresRunSearch
{
    /// <summary>The duration in microseconds (-1 while the run has not ended), as <see cref="RunLabels.DurationOf"/> defines it.</summary>
    internal const string DurationSql =
        "CASE WHEN data->>'CompletedAt' IS NULL THEN -1::bigint ELSE GREATEST(0, (EXTRACT(EPOCH FROM ((data->>'CompletedAt')::timestamptz - COALESCE((data->>'StartedAt')::timestamptz, created_at))) * 1000000)::bigint) END";

    /// <summary>The WHERE clause of the filters (without the cursor) and its parameters.</summary>
    internal static (string Where, List<RunSqlParameter> Parameters) Where(RunSearchQuery query)
    {
        var sql = new StringBuilder("tenant_id = @tenant");
        var parameters = new List<RunSqlParameter> { new("tenant", query.TenantId) };

        if (query.OwnerUserId is { } owner)
        {
            sql.Append(" AND data->>'UserId' = @owner");
            parameters.Add(new("owner", owner));
        }

        if (query.AgentId is { } agent)
        {
            sql.Append(" AND data->'AgentId'->>'Value' = @agent");
            parameters.Add(new("agent", agent.ToString("D", CultureInfo.InvariantCulture)));
        }

        if (query.AgentNameFilter is { } name)
        {
            sql.Append(" AND data->>'AgentName' = @agentName");
            parameters.Add(new("agentName", name));
        }

        if (query.StateFilter is { } states)
        {
            sql.Append(" AND state = ANY(@states)");
            parameters.Add(new("states", states.Select(state => state.ToString()).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text));
        }

        if (query.CreatedFrom is { } from)
        {
            sql.Append(" AND created_at >= @from");
            parameters.Add(new("from", from.UtcDateTime));
        }

        if (query.CreatedTo is { } to)
        {
            sql.Append(" AND created_at < @to");
            parameters.Add(new("to", to.UtcDateTime));
        }

        if (query.TextFilter is { } text)
        {
            // ILIKE over the preview (the pg_trgm index serves it); the phrase is escaped so %, _ and \ match literally.
            sql.Append(" AND data->>'InputPreview' ILIKE @text ESCAPE '\\'");
            parameters.Add(new("text", "%" + EscapeLike(text) + "%"));
        }

        if (query.SessionId is { } session)
        {
            sql.Append(" AND data->>'SessionId' = @session");
            parameters.Add(new("session", session));
        }

        if (query.Provider is { } provider)
        {
            sql.Append(" AND data->>'ResolvedChatClientName' = @provider");
            parameters.Add(new("provider", provider));
        }

        if (query.Model is { } model)
        {
            sql.Append(" AND data->>'ResolvedModelId' = @model");
            parameters.Add(new("model", model));
        }

        if (query.BrandId is { } brand)
        {
            sql.Append(" AND data->>'BrandId' = @brand");
            parameters.Add(new("brand", brand));
        }

        if (!query.IncludeChildren) sql.Append(" AND data->>'ParentRunId' IS NULL");
        return (sql.ToString(), parameters);
    }

    /// <summary>
    /// The statement of one page: the run documents plus the sort key columns the next cursor is built from (the stored column values, not the
    /// document, which keeps more precision than the column). The page asks for <paramref name="take"/> rows (the limit plus one).
    /// Columns: data, created_at, id, dur (dur is -1 for the created-time orders).
    /// </summary>
    internal static (string Sql, List<RunSqlParameter> Parameters) Page(RunSearchQuery query, int take)
    {
        var (where, parameters) = Where(query);
        parameters.Add(new("take", take));
        var cursor = query.Cursor;
        if (cursor is not null)
        {
            parameters.Add(new("cat", new DateTime(cursor.CreatedAtTicks, DateTimeKind.Utc)));
            parameters.Add(new("cid", cursor.Id));
        }

        if (query.Sort == RunSearchSort.DurationDesc)
        {
            if (cursor is not null) parameters.Add(new("cdur", cursor.DurationTicks < 0 ? -1L : cursor.DurationTicks / 10));
            var keyset = cursor is null
                ? string.Empty
                : " WHERE (dur < @cdur OR (dur = @cdur AND (created_at < @cat OR (created_at = @cat AND id < @cid))))";
            return (
                $"SELECT data, created_at, id, dur FROM (SELECT data, created_at, id, {DurationSql} AS dur FROM lari_agent_runs WHERE {where}) AS runs{keyset} ORDER BY dur DESC, created_at DESC, id DESC LIMIT @take",
                parameters);
        }

        var ascending = query.Sort == RunSearchSort.CreatedAsc;
        var compare = ascending ? ">" : "<";
        var cursorSql = cursor is null ? string.Empty : $" AND (created_at {compare} @cat OR (created_at = @cat AND id {compare} @cid))";
        var direction = ascending ? "ASC" : "DESC";
        return (
            $"SELECT data, created_at, id, -1::bigint AS dur FROM lari_agent_runs WHERE {where}{cursorSql} ORDER BY created_at {direction}, id {direction} LIMIT @take",
            parameters);
    }

    /// <summary>The count of the matching rows up to <paramref name="cap"/>: a bounded scan, never the whole table.</summary>
    internal static (string Sql, List<RunSqlParameter> Parameters) Count(RunSearchQuery query, int cap)
    {
        var (where, parameters) = Where(query);
        parameters.Add(new("cap", cap));
        return ($"SELECT count(*) FROM (SELECT 1 FROM lari_agent_runs WHERE {where} LIMIT @cap) AS capped", parameters);
    }

    /// <summary>The grouped filter choices (agents or owners), most runs first, one row more than <paramref name="top"/>.</summary>
    internal static (string Sql, List<RunSqlParameter> Parameters) Choices(RunFilterChoicesQuery query, bool agents, int top)
    {
        var sql = new StringBuilder("tenant_id = @tenant");
        var parameters = new List<RunSqlParameter> { new("tenant", query.TenantId) };
        if (query.CreatedFrom is { } from)
        {
            sql.Append(" AND created_at >= @from");
            parameters.Add(new("from", from.UtcDateTime));
        }

        if (query.CreatedTo is { } to)
        {
            sql.Append(" AND created_at < @to");
            parameters.Add(new("to", to.UtcDateTime));
        }

        if (agents && !string.IsNullOrWhiteSpace(query.AgentNamePrefix))
        {
            sql.Append(" AND data->>'AgentName' ILIKE @prefix ESCAPE '\\'");
            parameters.Add(new("prefix", EscapeLike(query.AgentNamePrefix.Trim()) + "%"));
        }

        if (!agents && query.OwnerUserIds is { } owners)
        {
            sql.Append(" AND data->>'UserId' = ANY(@owners)");
            parameters.Add(new("owners", owners.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text));
        }

        parameters.Add(new("take", top + 1));
        var select = agents
            ? "SELECT data->'AgentId'->>'Value' AS grp, max(data->>'AgentName') AS name, count(*) AS runs"
            : "SELECT data->>'UserId' AS grp, NULL::text AS name, count(*) AS runs";
        var where = agents ? sql.ToString() : sql + " AND data->>'UserId' <> ''";
        return ($"{select} FROM lari_agent_runs WHERE {where} GROUP BY 1 ORDER BY runs DESC, grp LIMIT @take", parameters);
    }

    /// <summary>One grouped query for the direct children of a page of runs.</summary>
    internal static (string Sql, List<RunSqlParameter> Parameters) ChildCounts(string tenantId, IReadOnlyCollection<AgentRunId> parentRunIds)
        => (
            "SELECT data->'ParentRunId'->>'Value' AS parent, count(*) FROM lari_agent_runs WHERE tenant_id = @tenant AND data->'ParentRunId'->>'Value' = ANY(@parents) GROUP BY 1",
            [
                new("tenant", tenantId),
                new("parents", parentRunIds.Select(id => id.Value.ToString("D", CultureInfo.InvariantCulture)).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text)
            ]);

    /// <summary>Escapes <c>\</c>, <c>%</c> and <c>_</c> so a phrase is matched literally by <c>LIKE</c>.</summary>
    internal static string EscapeLike(string text)
        => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}
