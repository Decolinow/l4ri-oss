using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lari.AI.Analytics.Parquet.Manifest;

/// <summary>
/// The manifest of one tenant and UTC day: which parts of which datasets are current, in which version. It is written last, so a
/// consumer that needs a consistent day reads the manifest first and the parts it lists; a consumer that globs the folders sees new
/// parts as soon as they are written (eventually consistent for one day).
/// </summary>
public sealed class UsageExportManifest
{
    /// <summary>The export schema version the day was written with (<see cref="Lari.AI.Analytics.Parquet.Schemas.UsageParquetSchema.Version"/>; 1 by default).</summary>
    public int Schema { get; set; } = 1;

    /// <summary>The tenant the day belongs to.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>The UTC day, <c>yyyy-MM-dd</c>.</summary>
    public string Date { get; set; } = string.Empty;

    /// <summary>Starts at 1 and grows by one every time the day is exported again.</summary>
    public int Version { get; set; }

    /// <summary>When this version of the day was written, in UTC.</summary>
    public DateTime ExportedAt { get; set; }

    /// <summary>Why this version was written: <c>initial</c>, <c>late-rows</c>, <c>repriced</c>, <c>rolled</c>, <c>schema</c> or <c>forced</c>.</summary>
    public string Reason { get; set; } = "initial";

    /// <summary>How the user keys in the files were derived, <c>hmac-sha256-hex</c> (<see cref="Lari.AI.Analytics.Parquet.Schemas.UsageParquetSchema.UserKeyAlgorithm"/>).</summary>
    public string UserKeyAlgorithm { get; set; } = string.Empty;

    /// <summary>The datasets of the day by name (<c>ledger</c>, <c>generation</c>, <c>rollup</c>).</summary>
    public Dictionary<string, UsageExportManifestDataset> Datasets { get; set; } = [];
}

/// <summary>The files of one dataset of a day.</summary>
public sealed class UsageExportManifestDataset
{
    /// <summary>Total number of rows of the dataset for the day, over all its parts.</summary>
    public long Rows { get; set; }

    /// <summary>The files of the dataset, in part order.</summary>
    public List<UsageExportManifestPart> Parts { get; set; } = [];
}

/// <summary>One Parquet file of a dataset and day.</summary>
public sealed class UsageExportManifestPart
{
    /// <summary>The logical storage key of the file (without the base path and tenant folder the storage layer adds), for example <c>usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Number of rows in the file.</summary>
    public long Rows { get; set; }

    /// <summary>Size of the file in bytes.</summary>
    public long Bytes { get; set; }

    /// <summary>Instant (UTC) of the earliest row of the file; <see langword="null"/> for a dataset that has no row instant (the rollup).</summary>
    public DateTime? MinTimestamp { get; set; }

    /// <summary>Instant (UTC) of the latest row of the file; <see langword="null"/> for a dataset that has no row instant (the rollup).</summary>
    public DateTime? MaxTimestamp { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(UsageExportManifest))]
internal sealed partial class UsageExportJsonContext : JsonSerializerContext;

/// <summary>Reads and writes the manifest JSON (source-generated, so it works in a trimmed host).</summary>
public static class UsageExportManifestJson
{
    /// <summary>Serializes the manifest to UTF-8 JSON: camel-case property names, indented, properties that are <see langword="null"/> left out.</summary>
    /// <param name="manifest">The manifest to write.</param>
    /// <returns>The JSON bytes.</returns>
    public static byte[] Serialize(UsageExportManifest manifest)
        => JsonSerializer.SerializeToUtf8Bytes(manifest, UsageExportJsonContext.Default.UsageExportManifest);

    /// <summary>The manifest in <paramref name="json"/>, or <see langword="null"/> when the bytes are not a manifest.</summary>
    public static UsageExportManifest? TryParse(ReadOnlySpan<byte> json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, UsageExportJsonContext.Default.UsageExportManifest);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
