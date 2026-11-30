using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Shared;

/// <summary>Small helpers the stores of this package share for typed, nullable parameters and timestamps.</summary>
internal static class PostgresSql
{
    /// <summary>A named parameter with an explicit type, so a null value is bound as <c>NULL</c> of that type.</summary>
    public static NpgsqlParameter Param(string name, NpgsqlDbType type, object? value)
        => new(name, type) { Value = value ?? DBNull.Value };

    public static NpgsqlParameter Timestamp(string name, DateTimeOffset? value)
        => Param(name, NpgsqlDbType.TimestampTz, value is { } v ? ToMicroseconds(v).UtcDateTime : null);

    public static NpgsqlParameter Jsonb(string name, string json)
        => new(name, NpgsqlDbType.Jsonb) { Value = json };

    /// <summary>Truncates to the microsecond a <c>timestamptz</c> column holds.</summary>
    public static DateTimeOffset ToMicroseconds(DateTimeOffset value)
    {
        var utc = value.UtcDateTime;
        return new DateTimeOffset(utc.Ticks - utc.Ticks % 10, TimeSpan.Zero);
    }

    public static DateTimeOffset ReadTimestamp(NpgsqlDataReader reader, int ordinal)
        => new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc), TimeSpan.Zero);

    public static DateTimeOffset? ReadNullableTimestamp(NpgsqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : ReadTimestamp(reader, ordinal);

    public static string? ReadNullableString(NpgsqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
