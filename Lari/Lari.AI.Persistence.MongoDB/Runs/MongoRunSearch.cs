using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Billing;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Runs;

/// <summary>
/// The filters, sort orders and pipelines of <see cref="MongoRunStore.SearchAsync"/>, as pure builders so the rendered output can be
/// pinned by offline tests (the stores run against a database only in the Docker-backed contract tests).
/// </summary>
internal static class MongoRunSearch
{
    /// <summary>The name of the computed duration field of the duration sort.</summary>
    internal const string DurationField = "_durationTicks";

    /// <summary>Every filter of the query except the cursor.</summary>
    internal static FilterDefinition<MongoAgentRun> Filter(RunSearchQuery query)
    {
        var filters = Builders<MongoAgentRun>.Filter;
        var all = new List<FilterDefinition<MongoAgentRun>> { filters.Eq(run => run.TenantId, query.TenantId) };
        if (query.OwnerUserId is { } owner) all.Add(filters.Eq(run => run.UserId, owner));
        if (query.AgentId is { } agent) all.Add(filters.Eq(run => run.AgentId, new AgentId(agent)));
        if (query.AgentNameFilter is { } name) all.Add(filters.Eq(run => run.AgentName, name));
        if (query.StateFilter is { } states) all.Add(filters.In(run => run.State, states));
        if (query.CreatedFrom is { } from) all.Add(filters.Gte(run => run.CreatedAt, from));
        if (query.CreatedTo is { } to) all.Add(filters.Lt(run => run.CreatedAt, to));
        if (query.TextFilter is { } text)
        {
            // A case-insensitive "contains" over the preview, like the other stores. The text is escaped: it is a phrase, never a pattern.
            all.Add(filters.Regex(run => run.InputPreview, new BsonRegularExpression(EscapePattern(text), "i")));
        }

        if (query.SessionId is { } session) all.Add(filters.Eq(run => run.SessionId, session));
        if (query.Provider is { } provider) all.Add(filters.Eq(run => run.ResolvedChatClientName, provider));
        if (query.Model is { } model) all.Add(filters.Eq(run => run.ResolvedModelId, model));
        if (query.BrandId is { } brand) all.Add(filters.Eq(run => run.BrandId, brand));
        if (!query.IncludeChildren) all.Add(filters.Eq(run => run.ParentRunId, null));
        return filters.And(all);
    }

    /// <summary>The keyset predicate of a created-time sort: strictly after the cursor, with the time bound added so the <c>$or</c> is only a residual check.</summary>
    internal static FilterDefinition<MongoAgentRun> CursorFilter(RunSearchCursor cursor)
    {
        var filters = Builders<MongoAgentRun>.Filter;
        var at = new DateTimeOffset(cursor.CreatedAtTicks, TimeSpan.Zero);
        var id = new AgentRunId(cursor.Id);
        return cursor.Sort == RunSearchSort.CreatedAsc
            ? filters.And(
                filters.Gte(run => run.CreatedAt, at),
                filters.Or(filters.Gt(run => run.CreatedAt, at), filters.And(filters.Eq(run => run.CreatedAt, at), filters.Gt(run => run.Id, id))))
            : filters.And(
                filters.Lte(run => run.CreatedAt, at),
                filters.Or(filters.Lt(run => run.CreatedAt, at), filters.And(filters.Eq(run => run.CreatedAt, at), filters.Lt(run => run.Id, id))));
    }

    /// <summary>The sort of a created-time order, ending with the run id.</summary>
    internal static SortDefinition<MongoAgentRun> Sort(RunSearchSort sort)
        => sort == RunSearchSort.CreatedAsc
            ? Builders<MongoAgentRun>.Sort.Ascending(run => run.CreatedAt).Ascending(run => run.Id)
            : Builders<MongoAgentRun>.Sort.Descending(run => run.CreatedAt).Descending(run => run.Id);

    /// <summary>
    /// The stages after the leading <c>$match</c> of the duration sort: the duration in ticks (the end minus the start, or the creation time when
    /// no start was recorded; -1 while the run has not ended, so it sorts last), the keyset predicate, the order and one page of runs.
    /// Mirrors <see cref="RunLabels.DurationOf"/>.
    /// </summary>
    internal static IReadOnlyList<BsonDocument> DurationStages(RunSearchCursor? cursor, int take)
    {
        var stages = new List<BsonDocument>
        {
            // A run that has not ended has no CompletedAt (null or missing): its duration is -1, so it sorts last.
            new("$addFields", new BsonDocument(DurationField, new BsonDocument("$cond", new BsonArray
            {
                new BsonDocument("$eq", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$CompletedAt.Ticks", BsonNull.Value }), BsonNull.Value }),
                -1L,
                new BsonDocument("$max", new BsonArray
                {
                    0L,
                    new BsonDocument("$subtract", new BsonArray
                    {
                        "$CompletedAt.Ticks",
                        new BsonDocument("$ifNull", new BsonArray { "$StartedAt.Ticks", "$CreatedAt.Ticks" })
                    })
                })
            })))
        };
        if (cursor is not null)
        {
            var id = new BsonBinaryData(cursor.Id, GuidRepresentation.Standard);
            stages.Add(new BsonDocument("$match", new BsonDocument("$or", new BsonArray
            {
                new BsonDocument(DurationField, new BsonDocument("$lt", cursor.DurationTicks)),
                new BsonDocument { { DurationField, cursor.DurationTicks }, { "CreatedAt.Ticks", new BsonDocument("$lt", cursor.CreatedAtTicks) } },
                new BsonDocument { { DurationField, cursor.DurationTicks }, { "CreatedAt.Ticks", cursor.CreatedAtTicks }, { "_id.Value", new BsonDocument("$lt", id) } }
            })));
        }

        stages.Add(new BsonDocument("$sort", new BsonDocument { { DurationField, -1 }, { "CreatedAt.Ticks", -1 }, { "_id.Value", -1 } }));
        stages.Add(new BsonDocument("$limit", take));
        return stages;
    }

    internal static PipelineDefinition<MongoAgentRun, BsonDocument> DurationPipeline(RunSearchQuery query, int take)
        => MongoUsagePipelines.Build(Filter(query), DurationStages(query.Cursor, take));

    /// <summary>The pipeline that counts the direct children of a set of runs: one group per parent.</summary>
    internal static PipelineDefinition<MongoAgentRun, BsonDocument> ChildCountPipeline(string tenantId, IReadOnlyCollection<AgentRunId> parentRunIds)
    {
        var filters = Builders<MongoAgentRun>.Filter;
        return MongoUsagePipelines.Build(
            filters.And(filters.Eq(run => run.TenantId, tenantId), filters.In(run => run.ParentRunId, parentRunIds)),
            [new BsonDocument("$group", new BsonDocument { { "_id", "$ParentRunId.Value" }, { "Children", new BsonDocument("$sum", 1) } })]);
    }

    /// <summary>The filter of the filter-choices query: the tenant, the window, an agent name prefix and an owner list.</summary>
    internal static FilterDefinition<MongoAgentRun> ChoicesFilter(RunFilterChoicesQuery query, bool agents)
    {
        var filters = Builders<MongoAgentRun>.Filter;
        var all = new List<FilterDefinition<MongoAgentRun>> { filters.Eq(run => run.TenantId, query.TenantId) };
        if (query.CreatedFrom is { } from) all.Add(filters.Gte(run => run.CreatedAt, from));
        if (query.CreatedTo is { } to) all.Add(filters.Lt(run => run.CreatedAt, to));
        if (agents && !string.IsNullOrWhiteSpace(query.AgentNamePrefix))
        {
            all.Add(filters.Regex(run => run.AgentName, new BsonRegularExpression("^" + EscapePattern(query.AgentNamePrefix.Trim()), "i")));
        }

        if (!agents && query.OwnerUserIds is { } owners) all.Add(filters.In(run => run.UserId, owners));
        return filters.And(all);
    }

    /// <summary>The grouped choices: one group per agent (with the greatest stored name) or per owner, most runs first, one row more than <paramref name="top"/>.</summary>
    internal static PipelineDefinition<MongoAgentRun, BsonDocument> ChoicesPipeline(RunFilterChoicesQuery query, bool agents, int top)
    {
        var group = agents
            ? new BsonDocument { { "_id", "$AgentId.Value" }, { "Name", new BsonDocument("$max", "$AgentName") }, { "Runs", new BsonDocument("$sum", 1) } }
            : new BsonDocument { { "_id", "$UserId" }, { "Runs", new BsonDocument("$sum", 1) } };
        return MongoUsagePipelines.Build(
            ChoicesFilter(query, agents),
            [
                new BsonDocument("$group", group),
                new BsonDocument("$sort", new BsonDocument { { "Runs", -1 }, { "_id", 1 } }),
                new BsonDocument("$limit", top + 1)
            ]);
    }

    /// <summary>Escapes every character that is not a letter, a digit, a space or an underscore, so the phrase matches literally in a regular expression.</summary>
    internal static string EscapePattern(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length * 2);
        foreach (var character in text)
        {
            if (!char.IsLetterOrDigit(character) && character is not (' ' or '_') && character < 128) builder.Append('\\');
            builder.Append(character);
        }

        return builder.ToString();
    }
}
