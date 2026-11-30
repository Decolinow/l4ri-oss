using Lari.AI.Analytics.Parquet.Keys;
using Lari.AI.Analytics.Parquet.Schemas;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Analytics.Parquet.Writers;

/// <summary>A rollup row with the facts of the rolled day it came from.</summary>
internal sealed record RollupExportRow(UsageRollupRow Row, DateTimeOffset RolledAt, int SchemaVersion);

/// <summary>
/// The schema v1 columns of the <c>rollup</c> dataset: one row per rollup row of a UTC day. The empty-string sentinels of the rollup
/// (no user, agent, provider, model, executor, operation or currency) and the "no purpose" value are written as null, and the user id
/// as the user key.
/// </summary>
internal static class RollupRowWriter
{
    public static ParquetDatasetSchema<RollupExportRow> Create(UsageUserKey userKey)
    {
        ArgumentNullException.ThrowIfNull(userKey);
        return new ParquetDatasetSchema<RollupExportRow>(
            UsageExportDataset.Rollup,
            [
                ParquetColumn<RollupExportRow>.String("tenant_id", r => r.Row.TenantId, required: true),
                ParquetColumn<RollupExportRow>.Date("day", r => r.Row.Day),
                ParquetColumn<RollupExportRow>.String("kind", r => r.Row.Kind.ToString(), required: true),
                ParquetColumn<RollupExportRow>.String("user_key", r => userKey.Compute(r.Row.TenantId, r.Row.UserId)),
                ParquetColumn<RollupExportRow>.String("agent_id", r => NullIfEmpty(r.Row.AgentId)),
                ParquetColumn<RollupExportRow>.String("provider", r => NullIfEmpty(r.Row.Provider)),
                ParquetColumn<RollupExportRow>.String("model", r => NullIfEmpty(r.Row.Model)),
                ParquetColumn<RollupExportRow>.String("executor", r => NullIfEmpty(r.Row.Executor)),
                ParquetColumn<RollupExportRow>.String("operation", r => NullIfEmpty(r.Row.Operation)),
                ParquetColumn<RollupExportRow>.String("currency", r => NullIfEmpty(r.Row.Currency)),
                ParquetColumn<RollupExportRow>.String("purpose", r => PurposeName(r.Row.Purpose)),
                ParquetColumn<RollupExportRow>.Int64("calls", r => r.Row.Measures.Calls),
                ParquetColumn<RollupExportRow>.Int64("tokens", r => r.Row.Measures.Tokens),
                ParquetColumn<RollupExportRow>.Int64("input_tokens", r => r.Row.Measures.InputTokens),
                ParquetColumn<RollupExportRow>.Int64("output_tokens", r => r.Row.Measures.OutputTokens),
                ParquetColumn<RollupExportRow>.Int64("cache_read_tokens", r => r.Row.Measures.CacheReadTokens),
                ParquetColumn<RollupExportRow>.Int64("cache_write_tokens", r => r.Row.Measures.CacheWriteTokens),
                ParquetColumn<RollupExportRow>.Int64("cache_write_1h_tokens", r => r.Row.Measures.CacheWrite1hTokens),
                ParquetColumn<RollupExportRow>.Int64("reasoning_tokens", r => r.Row.Measures.ReasoningTokens),
                ParquetColumn<RollupExportRow>.Int64("unpriced_calls", r => r.Row.Measures.UnpricedCalls),
                ParquetColumn<RollupExportRow>.Int64("unavailable_calls", r => r.Row.Measures.UnavailableCalls),
                ParquetColumn<RollupExportRow>.Int64("estimated_calls", r => r.Row.Measures.EstimatedCalls),
                ParquetColumn<RollupExportRow>.Int64("partial_calls", r => r.Row.Measures.PartialCalls),
                ParquetColumn<RollupExportRow>.Int64("sessions", r => r.Row.Measures.Sessions),
                ParquetColumn<RollupExportRow>.Decimal("cost", r => r.Row.Measures.Cost),
                ParquetColumn<RollupExportRow>.Decimal("units", r => r.Row.Measures.Units),
                ParquetColumn<RollupExportRow>.Timestamp("rolled_at", r => r.RolledAt),
                ParquetColumn<RollupExportRow>.Int32("schema_version", r => r.SchemaVersion),
            ],
            _ => null);
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? PurposeName(int purpose)
        => purpose == UsageRollupRow.NoPurpose ? null : Enum.IsDefined((EmbeddingUsagePurpose)purpose) ? ((EmbeddingUsagePurpose)purpose).ToString() : purpose.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
