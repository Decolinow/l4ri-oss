using Lari.AI.Analytics.Parquet.Keys;
using Lari.AI.Analytics.Parquet.Schemas;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Analytics.Parquet.Writers;

/// <summary>The schema v1 columns of the <c>ledger</c> dataset: one row per usage ledger row, user ids replaced by the user key.</summary>
internal static class LedgerRowWriter
{
    public static ParquetDatasetSchema<EmbeddingUsageRecord> Create(UsageUserKey userKey)
    {
        ArgumentNullException.ThrowIfNull(userKey);
        return new ParquetDatasetSchema<EmbeddingUsageRecord>(
            UsageExportDataset.Ledger,
            [
                ParquetColumn<EmbeddingUsageRecord>.String("tenant_id", r => r.TenantId, required: true),
                ParquetColumn<EmbeddingUsageRecord>.String("id", r => r.Id.ToString("D"), required: true),
                ParquetColumn<EmbeddingUsageRecord>.Timestamp("timestamp", r => r.Timestamp),
                ParquetColumn<EmbeddingUsageRecord>.String("purpose", r => r.Purpose.ToString(), required: true),
                ParquetColumn<EmbeddingUsageRecord>.String("user_key", r => userKey.Compute(r.TenantId, r.UserId)),
                ParquetColumn<EmbeddingUsageRecord>.String("session_id", r => r.SessionId),
                ParquetColumn<EmbeddingUsageRecord>.String("run_id", r => r.RunId),
                ParquetColumn<EmbeddingUsageRecord>.String("root_run_id", r => r.RootRunId),
                ParquetColumn<EmbeddingUsageRecord>.String("agent_id", r => r.AgentId),
                ParquetColumn<EmbeddingUsageRecord>.String("provider", r => r.ModuleName),
                ParquetColumn<EmbeddingUsageRecord>.String("executor", r => r.Executor),
                ParquetColumn<EmbeddingUsageRecord>.String("model", r => r.Model),
                ParquetColumn<EmbeddingUsageRecord>.String("collection", r => r.Collection),
                ParquetColumn<EmbeddingUsageRecord>.Int64("tokens", r => (long)r.Tokens),
                ParquetColumn<EmbeddingUsageRecord>.OptInt64("input_tokens", r => r.InputTokens),
                ParquetColumn<EmbeddingUsageRecord>.OptInt64("output_tokens", r => r.OutputTokens),
                ParquetColumn<EmbeddingUsageRecord>.OptInt64("cache_read_tokens", r => r.CacheReadTokens),
                ParquetColumn<EmbeddingUsageRecord>.OptInt64("cache_write_tokens", r => r.CacheWriteTokens),
                ParquetColumn<EmbeddingUsageRecord>.OptInt64("cache_write_1h_tokens", r => r.CacheWrite1hTokens),
                ParquetColumn<EmbeddingUsageRecord>.OptInt64("reasoning_tokens", r => r.ReasoningTokens),
                ParquetColumn<EmbeddingUsageRecord>.OptDecimal("cost", r => r.Cost),
                ParquetColumn<EmbeddingUsageRecord>.String("currency", r => r.Currency),
                ParquetColumn<EmbeddingUsageRecord>.OptTimestamp("repriced_at", r => r.RepricedAt),
                ParquetColumn<EmbeddingUsageRecord>.Bool("is_estimated", r => r.IsEstimated),
                ParquetColumn<EmbeddingUsageRecord>.Bool("is_partial", r => r.IsPartial),
                ParquetColumn<EmbeddingUsageRecord>.Bool("usage_unavailable", r => r.UsageUnavailable),
                ParquetColumn<EmbeddingUsageRecord>.String("service_tier", r => r.ServiceTier),
            ],
            r => r.Timestamp);
    }
}
