using Lari.AI.Analytics.Parquet.Writers;
using Lari.AI.Core.Billing.Domain;
using Parquet.Schema;

namespace Lari.AI.Analytics.Parquet.Schemas;

/// <summary>The columns of one exported dataset over its source row type, with the instant of a row and the Parquet schema built from the columns.</summary>
/// <typeparam name="TRow">The source row type of the dataset.</typeparam>
internal sealed class ParquetDatasetSchema<TRow>
{
    public ParquetDatasetSchema(
        UsageExportDataset dataset,
        IReadOnlyList<ParquetColumn<TRow>> columns,
        Func<TRow, DateTimeOffset?> timestampOf)
    {
        Dataset = dataset;
        Columns = columns;
        TimestampOf = timestampOf;
        Schema = new ParquetSchema(columns.Select(column => (Field)column.Field).ToArray());
    }

    public UsageExportDataset Dataset { get; }

    public IReadOnlyList<ParquetColumn<TRow>> Columns { get; }

    /// <summary>The instant of a row, for the minimum and maximum timestamp of a part; null for a dataset without one (the rollup).</summary>
    public Func<TRow, DateTimeOffset?> TimestampOf { get; }

    public ParquetSchema Schema { get; }
}

/// <summary>
/// The constants of the export file layout: schema version 1, the metadata keys every file carries, and the dataset names used in keys. A schema
/// version names a path (<c>v1</c>): a renamed, removed or re-typed column starts <c>v2</c> in a new path and the <c>v1</c> path stays in place;
/// new nullable columns are additive inside a version.
/// </summary>
public static class UsageParquetSchema
{
    /// <summary>The schema version of the files this build writes (<see cref="UsageExportSchema.Current"/>).</summary>
    public const int Version = UsageExportSchema.Current;

    /// <summary>The path segment of the schema version, <c>v1</c>.</summary>
    public static string VersionSegment => $"v{Version}";

    /// <summary>Key of the file metadata entry that holds the schema version (the value is the number, for example <c>1</c>).</summary>
    public const string MetadataSchemaVersion = "lari.schema_version";
    /// <summary>Key of the file metadata entry that holds the dataset name (<c>ledger</c>, <c>generation</c> or <c>rollup</c>).</summary>
    public const string MetadataDataset = "lari.dataset";
    /// <summary>Key of the file metadata entry that holds the tenant id.</summary>
    public const string MetadataTenantId = "lari.tenant_id";
    /// <summary>Key of the file metadata entry that holds the UTC day, <c>yyyy-MM-dd</c>.</summary>
    public const string MetadataDay = "lari.day";
    /// <summary>Key of the file metadata entry that holds the time the file was written, UTC, <c>yyyy-MM-dd'T'HH:mm:ss'Z'</c>.</summary>
    public const string MetadataExportedAt = "lari.exported_at";
    /// <summary>Key of the file metadata entry that holds the number of rows written to this file; it is added to the footer by the writer after the rows are written.</summary>
    public const string MetadataRowCount = "lari.row_count";
    /// <summary>Key of the file metadata entry that holds the user-key algorithm (<see cref="UserKeyAlgorithm"/>).</summary>
    public const string MetadataUserKeyAlgorithm = "lari.user_key_algorithm";

    /// <summary>The key algorithm named in the metadata and in the manifest.</summary>
    public const string UserKeyAlgorithm = "hmac-sha256-hex";

    /// <summary>The dataset name used in keys and in the manifest (<c>ledger</c>, <c>generation</c>, <c>rollup</c>).</summary>
    public static string DatasetName(UsageExportDataset dataset) => dataset switch
    {
        UsageExportDataset.Ledger => "ledger",
        UsageExportDataset.Generation => "generation",
        UsageExportDataset.Rollup => "rollup",
        _ => throw new ArgumentOutOfRangeException(nameof(dataset), dataset, null)
    };
}
