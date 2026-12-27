using Lari.AI.Core.Billing.Domain;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>
/// The aggregation stages of the usage stores. Every pipeline starts with the typed time-range <c>$match</c> the stores build with the
/// driver (a comparison of the whole <c>Timestamp</c> sub-document, which <c>ix_tenant_timestamp_id</c> serves), then one of the
/// <c>$group</c> stages below. The rules (trimmed dimensions, "" for none, USD for a blank ledger currency, a null cost is unpriced)
/// are those of <see cref="UsageRollupFold"/>; the persistence tests run both over the same rows and compare them.
/// </summary>
/// <remarks>
/// <c>Timestamp</c> and <c>CreatedAt</c> are sub-documents <c>{ DateTime (UTC, ms), Ticks, Offset }</c>, so the day of a row is
/// <c>$Timestamp.DateTime</c> formatted in UTC. <c>$sum</c> ignores null and missing, so a row without a token count adds zero, like the fold.
/// </remarks>
internal static class MongoUsagePipelines
{
    /// <summary><c>{ $trim: { input: { $ifNull: ["$field", ""] } } }</c>: the dimension value of a possibly missing or blank string.</summary>
    internal static BsonDocument Normalize(string field)
        => new("$trim", new BsonDocument("input", new BsonDocument("$ifNull", new BsonArray { "$" + field, string.Empty })));

    private static BsonDocument Day(string timestampField)
        => new("$dateToString", new BsonDocument { { "format", "%Y-%m-%d" }, { "date", "$" + timestampField + ".DateTime" }, { "timezone", "UTC" } });

    /// <summary>The currency: the trimmed value, or USD when it is blank.</summary>
    private static BsonDocument CurrencyOrDefault(string field)
        => new("$let", new BsonDocument
        {
            { "vars", new BsonDocument("c", Normalize(field)) },
            { "in", new BsonDocument("$cond", new BsonArray { new BsonDocument("$eq", new BsonArray { "$$c", string.Empty }), UsageRollupRow.DefaultCurrency, "$$c" }) }
        });

    private static BsonDocument CountIf(BsonValue condition)
        => new("$sum", new BsonDocument("$cond", new BsonArray { condition, 1, 0 }));

    /// <summary>The <c>$group</c> stage of the ledger rollup (one row per UTC day and dimension tuple).</summary>
    internal static BsonDocument LedgerGroup()
        => new("$group", new BsonDocument
        {
            {
                "_id", new BsonDocument
                {
                    { "Day", Day("Timestamp") },
                    { "UserId", Normalize("UserId") },
                    { "AgentId", Normalize("AgentId") },
                    { "Provider", Normalize("ModuleName") },
                    { "Model", Normalize("Model") },
                    { "Purpose", "$Purpose" },
                    { "Executor", Normalize("Executor") },
                    {
                        "Operation", new BsonDocument("$cond", new BsonArray
                        {
                            new BsonDocument("$eq", new BsonArray { "$Purpose", (int)EmbeddingUsagePurpose.GenerationUnpriced }),
                            Normalize("Collection"),
                            string.Empty
                        })
                    },
                    { "Currency", CurrencyOrDefault("Currency") }
                }
            },
            { "Calls", new BsonDocument("$sum", 1) },
            { "Tokens", new BsonDocument("$sum", "$Tokens") },
            { "InputTokens", new BsonDocument("$sum", "$InputTokens") },
            { "OutputTokens", new BsonDocument("$sum", "$OutputTokens") },
            { "CacheReadTokens", new BsonDocument("$sum", "$CacheReadTokens") },
            { "CacheWriteTokens", new BsonDocument("$sum", "$CacheWriteTokens") },
            { "CacheWrite1hTokens", new BsonDocument("$sum", "$CacheWrite1hTokens") },
            { "ReasoningTokens", new BsonDocument("$sum", "$ReasoningTokens") },
            { "Cost", new BsonDocument("$sum", "$Cost") },
            { "UnpricedCalls", CountIf(new BsonDocument("$eq", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$Cost", BsonNull.Value }), BsonNull.Value })) },
            { "UnavailableCalls", CountIf(new BsonDocument("$eq", new BsonArray { "$UsageUnavailable", true })) },
            { "EstimatedCalls", CountIf(new BsonDocument("$eq", new BsonArray { "$IsEstimated", true })) },
            { "PartialCalls", CountIf(new BsonDocument("$eq", new BsonArray { "$IsPartial", true })) },
            // The greatest non-blank name of the group: $max ignores nothing but compares strings by bytes, and "" is the smallest.
            { "AgentName", new BsonDocument("$max", Normalize("AgentName")) }
        });

    /// <summary>The <c>$group</c> stage of the generation rollup: the same shape over <c>LineItem.*</c> and <c>ModelId</c>.</summary>
    internal static BsonDocument GenerationGroup()
        => new("$group", new BsonDocument
        {
            {
                "_id", new BsonDocument
                {
                    { "Day", Day("Timestamp") },
                    { "UserId", Normalize("UserId") },
                    { "AgentId", Normalize("AgentId") },
                    { "Provider", Normalize("LineItem.ProviderName") },
                    { "Model", Normalize("ModelId") },
                    { "Operation", Normalize("LineItem.Operation") },
                    { "Currency", CurrencyOrDefault("LineItem.Currency") }
                }
            },
            { "Calls", new BsonDocument("$sum", 1) },
            { "Units", new BsonDocument("$sum", "$LineItem.Units") },
            { "Cost", new BsonDocument("$sum", "$LineItem.TotalCost") },
            { "UnpricedCalls", CountIf(new BsonDocument("$eq", new BsonArray { "$Unpriced", true })) }
        });

    /// <summary>The <c>$group</c> stage of the sessions-started rollup: sessions per creation day, user and default agent.</summary>
    internal static BsonDocument SessionsGroup()
        => new("$group", new BsonDocument
        {
            {
                "_id", new BsonDocument
                {
                    { "Day", Day("CreatedAt") },
                    { "UserId", Normalize("UserId") },
                    { "AgentId", new BsonDocument("$ifNull", new BsonArray { "$DefaultAgentId.Value", BsonNull.Value }) }
                }
            },
            { "Sessions", new BsonDocument("$sum", 1) }
        });

    /// <summary>The <c>$group</c> stage of the budget sums: tokens and cost per user, agent and currency.</summary>
    internal static BsonDocument SumGroup()
        => new("$group", new BsonDocument
        {
            {
                "_id", new BsonDocument
                {
                    { "UserId", Normalize("UserId") },
                    { "AgentId", Normalize("AgentId") },
                    { "Currency", CurrencyOrDefault("Currency") }
                }
            },
            { "Tokens", new BsonDocument("$sum", "$Tokens") },
            { "Cost", new BsonDocument("$sum", "$Cost") },
            { "CacheReadTokens", new BsonDocument("$sum", "$CacheReadTokens") },
            { "CacheWriteTokens", new BsonDocument("$sum", "$CacheWriteTokens") }
        });

    /// <summary>The two stages that count rows per UTC day: keep only the day source, then group.</summary>
    internal static IReadOnlyList<BsonDocument> DayCounts(string timestampField)
        =>
        [
            new BsonDocument("$project", new BsonDocument { { "_id", 0 }, { timestampField + ".DateTime", 1 } }),
            new BsonDocument("$group", new BsonDocument { { "_id", Day(timestampField) }, { "Rows", new BsonDocument("$sum", 1) } })
        ];

    /// <summary>The whole pipeline: the typed filter rendered as the leading <c>$match</c>, then the stages.</summary>
    internal static PipelineDefinition<T, BsonDocument> Build<T>(FilterDefinition<T> match, IEnumerable<BsonDocument> stages)
    {
        var rendered = match.Render(new RenderArgs<T>(BsonSerializer.LookupSerializer<T>(), BsonSerializer.SerializerRegistry));
        return PipelineDefinition<T, BsonDocument>.Create(new[] { new BsonDocument("$match", rendered) }.Concat(stages));
    }

    // ---- reading a result row back ----

    internal static DateOnly ReadDay(BsonDocument key) => DateOnly.ParseExact(key["Day"].AsString, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    internal static string ReadText(BsonDocument key, string name)
        => key.TryGetValue(name, out var value) && value.IsString ? value.AsString : string.Empty;

    internal static long ReadLong(BsonDocument row, string name) => row.TryGetValue(name, out var value) && !value.IsBsonNull ? value.ToInt64() : 0;

    internal static decimal ReadDecimal(BsonDocument row, string name) => row.TryGetValue(name, out var value) && !value.IsBsonNull ? value.ToDecimal() : 0m;

    /// <summary>A default agent id as the pipeline returns it: a UUID (binary), a string, or nothing.</summary>
    internal static string ReadAgent(BsonDocument key)
    {
        if (!key.TryGetValue("AgentId", out var value) || value.IsBsonNull) return string.Empty;
        if (value is BsonBinaryData binary)
        {
            return (binary.SubType == BsonBinarySubType.UuidLegacy
                ? binary.ToGuid(GuidRepresentation.CSharpLegacy)
                : binary.ToGuid(GuidRepresentation.Standard)).ToString();
        }

        return value.IsString ? value.AsString : string.Empty;
    }

    internal static UsageRollupRow ReadLedgerRow(string tenantId, BsonDocument row)
    {
        var key = row["_id"].AsBsonDocument;
        return new UsageRollupRow(
            tenantId, ReadDay(key), UsageRollupKind.Ledger,
            ReadText(key, "UserId"), ReadText(key, "AgentId"), ReadText(key, "Provider"), ReadText(key, "Model"),
            key["Purpose"].ToInt32(), ReadText(key, "Executor"), ReadText(key, "Operation"), ReadText(key, "Currency"),
            new UsageMeasures(
                Calls: ReadLong(row, "Calls"),
                Tokens: ReadLong(row, "Tokens"),
                InputTokens: ReadLong(row, "InputTokens"),
                OutputTokens: ReadLong(row, "OutputTokens"),
                CacheReadTokens: ReadLong(row, "CacheReadTokens"),
                CacheWriteTokens: ReadLong(row, "CacheWriteTokens"),
                CacheWrite1hTokens: ReadLong(row, "CacheWrite1hTokens"),
                ReasoningTokens: ReadLong(row, "ReasoningTokens"),
                Cost: ReadDecimal(row, "Cost"),
                UnpricedCalls: ReadLong(row, "UnpricedCalls"),
                UnavailableCalls: ReadLong(row, "UnavailableCalls"),
                EstimatedCalls: ReadLong(row, "EstimatedCalls"),
                PartialCalls: ReadLong(row, "PartialCalls")))
        {
            AgentName = ReadText(row, "AgentName")
        };
    }

    internal static UsageRollupRow ReadGenerationRow(string tenantId, BsonDocument row)
    {
        var key = row["_id"].AsBsonDocument;
        return new UsageRollupRow(
            tenantId, ReadDay(key), UsageRollupKind.Generation,
            ReadText(key, "UserId"), ReadText(key, "AgentId"), ReadText(key, "Provider"), ReadText(key, "Model"),
            UsageRollupRow.NoPurpose, string.Empty, ReadText(key, "Operation"), ReadText(key, "Currency"),
            new UsageMeasures(Calls: ReadLong(row, "Calls"), Cost: ReadDecimal(row, "Cost"), Units: ReadDecimal(row, "Units"), UnpricedCalls: ReadLong(row, "UnpricedCalls")));
    }

    internal static UsageRollupRow ReadSessionsRow(string tenantId, BsonDocument row)
    {
        var key = row["_id"].AsBsonDocument;
        return new UsageRollupRow(
            tenantId, ReadDay(key), UsageRollupKind.SessionsStarted,
            ReadText(key, "UserId"), ReadAgent(key), string.Empty, string.Empty,
            UsageRollupRow.NoPurpose, string.Empty, string.Empty, string.Empty,
            new UsageMeasures(Sessions: ReadLong(row, "Sessions")));
    }
}
