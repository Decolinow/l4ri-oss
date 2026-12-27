using Lari.AI.Analytics.Parquet.Keys;
using Lari.AI.Analytics.Parquet.Schemas;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Analytics.Parquet.Writers;

/// <summary>
/// The schema v1 columns of the <c>generation</c> dataset: one row per generation usage row. The operation is the full string
/// (<c>image:per_image</c>); <c>kind</c> is the part before the first colon and <c>unit</c> the part after it (null when there is none).
/// </summary>
internal static class GenerationRowWriter
{
    public static ParquetDatasetSchema<GenerationUsageRecord> Create(UsageUserKey userKey)
    {
        ArgumentNullException.ThrowIfNull(userKey);
        return new ParquetDatasetSchema<GenerationUsageRecord>(
            UsageExportDataset.Generation,
            [
                ParquetColumn<GenerationUsageRecord>.String("tenant_id", r => r.TenantId, required: true),
                ParquetColumn<GenerationUsageRecord>.String("id", r => r.Id.ToString("D"), required: true),
                ParquetColumn<GenerationUsageRecord>.Timestamp("timestamp", r => r.Timestamp),
                ParquetColumn<GenerationUsageRecord>.String("user_key", r => userKey.Compute(r.TenantId, r.UserId)),
                ParquetColumn<GenerationUsageRecord>.String("session_id", r => r.SessionId),
                ParquetColumn<GenerationUsageRecord>.String("run_id", r => r.RunId),
                ParquetColumn<GenerationUsageRecord>.String("agent_id", r => r.AgentId),
                ParquetColumn<GenerationUsageRecord>.String("operation", r => r.LineItem.Operation ?? string.Empty, required: true),
                ParquetColumn<GenerationUsageRecord>.String("kind", r => Kind(r.LineItem.Operation), required: true),
                ParquetColumn<GenerationUsageRecord>.String("unit", r => Unit(r.LineItem.Operation)),
                ParquetColumn<GenerationUsageRecord>.String("provider", r => r.LineItem.ProviderName ?? string.Empty, required: true),
                ParquetColumn<GenerationUsageRecord>.String("model_id", r => r.ModelId),
                ParquetColumn<GenerationUsageRecord>.String("variant", r => r.Variant),
                ParquetColumn<GenerationUsageRecord>.Decimal("units", r => r.LineItem.Units),
                ParquetColumn<GenerationUsageRecord>.Decimal("unit_cost", r => r.LineItem.UnitCost),
                // Null when the call could not be priced: an unknown cost is never exported as zero.
                ParquetColumn<GenerationUsageRecord>.OptDecimal("total_cost", r => r.Cost),
                ParquetColumn<GenerationUsageRecord>.String(
                    "currency", r => string.IsNullOrWhiteSpace(r.LineItem.Currency) ? UsageRollupRow.DefaultCurrency : r.LineItem.Currency, required: true),
                ParquetColumn<GenerationUsageRecord>.Bool("unpriced", r => r.Unpriced),
            ],
            r => r.Timestamp);
    }

    internal static string Kind(string? operation)
    {
        var text = operation ?? string.Empty;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? text : text[..colon];
    }

    internal static string? Unit(string? operation)
    {
        var text = operation ?? string.Empty;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 || colon == text.Length - 1 ? null : text[(colon + 1)..];
    }
}
