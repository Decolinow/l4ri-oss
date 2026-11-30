using Parquet;
using Parquet.Schema;
using FileMetaData = Parquet.Meta.FileMetaData;

namespace Lari.AI.Analytics.Parquet.Tests.Writers;

/// <summary>Reads a Parquet file back into plain column arrays (null for a null cell), for the tests only.</summary>
internal sealed class ParquetFileReader
{
    private ParquetFileReader(IReadOnlyList<string> columns, IReadOnlyDictionary<string, object?[]> data, IReadOnlyDictionary<string, string> metadata, int rowGroups, IReadOnlyList<DataField> fields, FileMetaData footer)
    {
        Columns = columns;
        Data = data;
        Metadata = metadata;
        RowGroups = rowGroups;
        Fields = fields;
        Footer = footer;
    }

    public IReadOnlyList<string> Columns { get; }

    public IReadOnlyDictionary<string, object?[]> Data { get; }

    public IReadOnlyDictionary<string, string> Metadata { get; }

    public int RowGroups { get; }

    public IReadOnlyList<DataField> Fields { get; }

    public FileMetaData Footer { get; }

    public int RowCount => Data.Count == 0 ? 0 : Data.Values.First().Length;

    public object? this[string column, int row] => Data[column][row];

    public static async Task<ParquetFileReader> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        await using var reader = await ParquetReader.CreateAsync(stream, new ParquetOptions { UseDateOnlyTypeForDates = true }, true, cancellationToken);
        var fields = reader.Schema.DataFields;
        var data = fields.ToDictionary(field => field.Name, _ => new List<object?>());
        for (var group = 0; group < reader.RowGroupCount; group++)
        {
            using var groupReader = reader.OpenRowGroupReader(group);
            var rows = checked((int)groupReader.RowCount);
            foreach (var field in fields)
            {
                data[field.Name].AddRange(await ReadColumnAsync(groupReader, field, rows, cancellationToken));
            }
        }

        return new ParquetFileReader(
            fields.Select(field => field.Name).ToArray(),
            data.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray()),
            reader.CustomMetadata,
            reader.RowGroupCount,
            fields,
            reader.Metadata!);
    }

    public static async Task<ParquetFileReader> ReadAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(bytes);
        return await ReadAsync(stream, cancellationToken);
    }

    private static async Task<object?[]> ReadColumnAsync(ParquetRowGroupReader group, DataField field, int rows, CancellationToken cancellationToken)
    {
        var clr = field.ClrType;
        if (clr == typeof(ReadOnlyMemory<char>) || clr == typeof(string))
        {
            var values = new string?[rows];
            await group.ReadAsync(field, values.AsMemory(), null, cancellationToken);
            return values.Cast<object?>().ToArray();
        }

        if (clr == typeof(long)) return await ReadAsync<long>(group, field, rows, cancellationToken);
        if (clr == typeof(int)) return await ReadAsync<int>(group, field, rows, cancellationToken);
        if (clr == typeof(bool)) return await ReadAsync<bool>(group, field, rows, cancellationToken);
        if (clr == typeof(decimal)) return await ReadAsync<decimal>(group, field, rows, cancellationToken);
        if (clr == typeof(DateTime)) return await ReadAsync<DateTime>(group, field, rows, cancellationToken);
        if (clr == typeof(DateOnly)) return await ReadAsync<DateOnly>(group, field, rows, cancellationToken);
        throw new NotSupportedException($"Column '{field.Name}' has the unexpected type {clr}.");
    }

    private static async Task<object?[]> ReadAsync<T>(ParquetRowGroupReader group, DataField field, int rows, CancellationToken cancellationToken)
        where T : struct
    {
        if (field.IsNullable)
        {
            var values = new T?[rows];
            await group.ReadAsync<T>(field, values.AsMemory(), null, cancellationToken);
            return values.Select(value => (object?)value).ToArray();
        }

        var plain = new T[rows];
        await group.ReadAsync(field, plain.AsMemory(), null, cancellationToken);
        return plain.Select(value => (object?)value).ToArray();
    }
}
