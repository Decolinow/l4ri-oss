using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace Lari.AI.Analytics.Parquet.Writers;

/// <summary>
/// One column of a dataset: its Parquet field and how it writes a row group from a slice of source rows. The writers use the
/// low-level <c>ParquetRowGroupWriter.WriteAsync</c> API, never the reflection serializer, so a trimmed host keeps working. Precision
/// rules live here, in one place: decimals are rounded half-even to <see cref="DecimalScale"/> fractional digits and timestamps are
/// truncated to whole microseconds before they are handed to the library.
/// </summary>
internal abstract class ParquetColumn<TRow>
{
    /// <summary>The precision of every decimal column (<c>DECIMAL(38,12)</c>).</summary>
    public const int DecimalPrecision = 38;

    /// <summary>The fractional digits of every decimal column.</summary>
    public const int DecimalScale = 12;

    public abstract DataField Field { get; }

    public abstract Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken);

    /// <summary>Rounds half-even to <see cref="DecimalScale"/> digits, the value the file holds.</summary>
    public static decimal RoundDecimal(decimal value) => Math.Round(value, DecimalScale, MidpointRounding.ToEven);

    /// <summary>The instant truncated to whole microseconds (a tick is 100 ns), as UTC.</summary>
    public static DateTime TruncateToMicroseconds(DateTimeOffset value)
    {
        var utc = value.UtcDateTime;
        return new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc);
    }

    public static ParquetColumn<TRow> String(string name, Func<TRow, string?> select, bool required = false)
        => new StringColumn(name, select, required);

    public static ParquetColumn<TRow> Int64(string name, Func<TRow, long> select) => new Int64Column(name, select);

    public static ParquetColumn<TRow> OptInt64(string name, Func<TRow, long?> select) => new NullableInt64Column(name, select);

    public static ParquetColumn<TRow> Int32(string name, Func<TRow, int> select) => new Int32Column(name, select);

    public static ParquetColumn<TRow> Bool(string name, Func<TRow, bool> select) => new BoolColumn(name, select);

    public static ParquetColumn<TRow> Decimal(string name, Func<TRow, decimal> select) => new DecimalColumn(name, select);

    public static ParquetColumn<TRow> OptDecimal(string name, Func<TRow, decimal?> select) => new NullableDecimalColumn(name, select);

    public static ParquetColumn<TRow> Timestamp(string name, Func<TRow, DateTimeOffset> select) => new TimestampColumn(name, select);

    public static ParquetColumn<TRow> OptTimestamp(string name, Func<TRow, DateTimeOffset?> select) => new NullableTimestampColumn(name, select);

    public static ParquetColumn<TRow> Date(string name, Func<TRow, DateOnly> select) => new DateColumn(name, select);

    private sealed class StringColumn(string name, Func<TRow, string?> select, bool required) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DataField<string>(name, !required);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new string[count];
            for (var i = 0; i < count; i++)
            {
                var value = select(rows[i]);
                values[i] = required ? value ?? throw new InvalidOperationException($"Column '{name}' is required but a row has no value.") : value!;
            }

            return group.WriteAsync(Field, values);
        }
    }

    private sealed class Int64Column(string name, Func<TRow, long> select) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DataField<long>(name);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new long[count];
            for (var i = 0; i < count; i++) values[i] = select(rows[i]);
            return group.WriteAsync<long>(Field, values, null, null, cancellationToken);
        }
    }

    private sealed class NullableInt64Column(string name, Func<TRow, long?> select) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DataField<long?>(name);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new long?[count];
            for (var i = 0; i < count; i++) values[i] = select(rows[i]);
            return group.WriteAsync<long>(Field, values, null, null, cancellationToken);
        }
    }

    private sealed class Int32Column(string name, Func<TRow, int> select) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DataField<int>(name);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new int[count];
            for (var i = 0; i < count; i++) values[i] = select(rows[i]);
            return group.WriteAsync<int>(Field, values, null, null, cancellationToken);
        }
    }

    private sealed class BoolColumn(string name, Func<TRow, bool> select) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DataField<bool>(name);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new bool[count];
            for (var i = 0; i < count; i++) values[i] = select(rows[i]);
            return group.WriteAsync<bool>(Field, values, null, null, cancellationToken);
        }
    }

    private sealed class DecimalColumn(string name, Func<TRow, decimal> select) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DecimalDataField(name, DecimalPrecision, DecimalScale, isNullable: false);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new decimal[count];
            for (var i = 0; i < count; i++) values[i] = RoundDecimal(select(rows[i]));
            return group.WriteAsync<decimal>(Field, values, null, null, cancellationToken);
        }
    }

    private sealed class NullableDecimalColumn(string name, Func<TRow, decimal?> select) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DecimalDataField(name, DecimalPrecision, DecimalScale, isNullable: true);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new decimal?[count];
            for (var i = 0; i < count; i++) values[i] = select(rows[i]) is { } value ? RoundDecimal(value) : null;
            return group.WriteAsync<decimal>(Field, values, null, null, cancellationToken);
        }
    }

    private sealed class TimestampColumn(string name, Func<TRow, DateTimeOffset> select) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DateTimeDataField(name, DateTimeFormat.Timestamp, isAdjustedToUTC: true, unit: DateTimeTimeUnit.Micros, isNullable: false);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new DateTime[count];
            for (var i = 0; i < count; i++) values[i] = TruncateToMicroseconds(select(rows[i]));
            return group.WriteAsync<DateTime>(Field, values, null, null, cancellationToken);
        }
    }

    private sealed class NullableTimestampColumn(string name, Func<TRow, DateTimeOffset?> select) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DateTimeDataField(name, DateTimeFormat.Timestamp, isAdjustedToUTC: true, unit: DateTimeTimeUnit.Micros, isNullable: true);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new DateTime?[count];
            for (var i = 0; i < count; i++) values[i] = select(rows[i]) is { } value ? TruncateToMicroseconds(value) : null;
            return group.WriteAsync<DateTime>(Field, values, null, null, cancellationToken);
        }
    }

    private sealed class DateColumn(string name, Func<TRow, DateOnly> select) : ParquetColumn<TRow>
    {
        public override DataField Field { get; } = new DataField<DateOnly>(name);

        public override Task WriteAsync(ParquetRowGroupWriter group, TRow[] rows, int count, CancellationToken cancellationToken)
        {
            var values = new DateOnly[count];
            for (var i = 0; i < count; i++) values[i] = select(rows[i]);
            return group.WriteAsync<DateOnly>(Field, values, null, null, cancellationToken);
        }
    }
}
