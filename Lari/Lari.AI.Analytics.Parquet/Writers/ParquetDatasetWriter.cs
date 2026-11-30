using Lari.AI.Analytics.Parquet.Schemas;
using Parquet;

namespace Lari.AI.Analytics.Parquet.Writers;

/// <summary>A one-item lookahead over a stream of rows, so a part knows whether more rows follow without losing one.</summary>
internal sealed class RowCursor<TRow> : IAsyncDisposable
{
    private readonly IAsyncEnumerator<TRow> _inner;
    private bool _hasPeeked;
    private bool _peekResult;

    public RowCursor(IAsyncEnumerable<TRow> source, CancellationToken cancellationToken = default)
        => _inner = source.GetAsyncEnumerator(cancellationToken);

    public TRow Current => _inner.Current;

    /// <summary>True when another row can be taken (reads it ahead once).</summary>
    public async ValueTask<bool> HasNextAsync()
    {
        if (!_hasPeeked)
        {
            _peekResult = await _inner.MoveNextAsync().ConfigureAwait(false);
            _hasPeeked = true;
        }

        return _peekResult;
    }

    /// <summary>Takes the next row; false when the stream is exhausted.</summary>
    public async ValueTask<bool> TakeAsync()
    {
        if (!await HasNextAsync().ConfigureAwait(false))
        {
            return false;
        }

        _hasPeeked = false;
        return true;
    }

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>What one written file holds.</summary>
/// <param name="Rows">The rows written.</param>
/// <param name="MinTimestamp">The oldest row timestamp (rows come in timestamp order), or null for a dataset without one.</param>
/// <param name="MaxTimestamp">The newest row timestamp, or null.</param>
internal sealed record WrittenParquetFile(long Rows, DateTimeOffset? MinTimestamp, DateTimeOffset? MaxTimestamp);

/// <summary>
/// Writes one Parquet file of a dataset from a stream of rows, with the low-level Parquet.Net API: row groups of
/// <see cref="DefaultRowGroupSize"/> rows (only one group of rows is held in memory), the configured compression, and the file
/// metadata of the layout. The caller owns the destination stream, which must be seekable (the export uses a temporary file).
/// </summary>
internal sealed class ParquetDatasetWriter
{
    /// <summary>The rows of one row group.</summary>
    public const int DefaultRowGroupSize = 50_000;

    private readonly CompressionMethod _compression;
    private readonly int _rowGroupSize;

    public ParquetDatasetWriter(string compression, int rowGroupSize = DefaultRowGroupSize)
    {
        _compression = ParseCompression(compression);
        ArgumentOutOfRangeException.ThrowIfLessThan(rowGroupSize, 1);
        _rowGroupSize = rowGroupSize;
    }

    public static CompressionMethod ParseCompression(string compression) => compression switch
    {
        "snappy" => CompressionMethod.Snappy,
        "zstd" => CompressionMethod.Zstd,
        _ => throw new ArgumentException($"Unknown compression '{compression}'; use snappy or zstd.", nameof(compression))
    };

    /// <summary>
    /// Writes up to <paramref name="maxRows"/> rows taken from <paramref name="rows"/> to <paramref name="destination"/> and stops, leaving
    /// the remaining rows in the cursor for the next part. <paramref name="metadata"/> is written to the footer with
    /// <c>lari.row_count</c> added.
    /// </summary>
    public async ValueTask<WrittenParquetFile> WriteAsync<TRow>(
        Stream destination,
        ParquetDatasetSchema<TRow> schema,
        RowCursor<TRow> rows,
        int maxRows,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);

        var options = new ParquetOptions { CompressionMethod = _compression, UseDateOnlyTypeForDates = true };
        long written = 0;
        DateTimeOffset? min = null, max = null;
        var buffer = new TRow[Math.Min(_rowGroupSize, maxRows)];

        await using (var writer = await ParquetWriter.CreateAsync(schema.Schema, destination, options, false, cancellationToken).ConfigureAwait(false))
        {
            while (written < maxRows && await rows.HasNextAsync().ConfigureAwait(false))
            {
                var count = 0;
                while (count < buffer.Length && written + count < maxRows && await rows.TakeAsync().ConfigureAwait(false))
                {
                    var row = rows.Current;
                    buffer[count++] = row;
                    if (schema.TimestampOf(row) is { } timestamp)
                    {
                        min ??= timestamp;
                        max = timestamp;
                    }
                }

                if (count == 0)
                {
                    break;
                }

                using (var group = writer.CreateRowGroup())
                {
                    foreach (var column in schema.Columns)
                    {
                        await column.WriteAsync(group, buffer, count, cancellationToken).ConfigureAwait(false);
                    }
                }

                written += count;
                Array.Clear(buffer, 0, count);
            }

            var footer = new Dictionary<string, string>(metadata) { [UsageParquetSchema.MetadataRowCount] = written.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            writer.CustomMetadata = footer;
        }

        return new WrittenParquetFile(written, min, max);
    }
}
