using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace Lari.AI.Persistence.MongoDB.Serialization;

/// <summary>
/// Stores a <see cref="DateTimeOffset"/> in the driver's own document shape, always as the UTC reading of the instant.
/// </summary>
/// <remarks>
/// <para>
/// The driver writes a <see cref="DateTimeOffset"/> as <c>{ DateTime (UTC, milliseconds), Ticks (of the local clock reading), Offset (minutes) }</c>
/// and MongoDB compares sub-documents field by field. The leading UTC <c>DateTime</c> makes sorts and ranges follow the instant, but two
/// readings of one instant differ in <c>Ticks</c>, so an inclusive or exclusive bound, a keyset-cursor tie and an equality on a date field are
/// only exact when every stored value and every query value is in UTC. This serializer writes (and therefore also serializes filter and update
/// values) with <c>Ticks</c> in UTC and <c>Offset</c> 0. The document shape is exactly the driver's, so no migration is needed.
/// </para>
/// <para>
/// Reading is lenient: a document stored earlier with another offset is read at full precision (<c>Ticks</c> and <c>Offset</c>) and returned as
/// UTC, the same instant. Such legacy documents still sort by their instant; only an exact comparison within one millisecond of a bound, or an
/// equality on the whole field, can be misjudged for them (see the MongoDB persistence documentation for the optional one-off normalization).
/// </para>
/// </remarks>
public sealed class UtcDateTimeOffsetSerializer : StructSerializerBase<DateTimeOffset>
{
    private readonly DateTimeOffsetSerializer _document = new(BsonType.Document);
    private readonly DateTimeOffsetSerializer _array = new(BsonType.Array);
    private readonly DateTimeOffsetSerializer _string = new(BsonType.String);

    /// <summary>The shared instance.</summary>
    public static UtcDateTimeOffsetSerializer Instance { get; } = new();

    /// <inheritdoc />
    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, DateTimeOffset value)
        => _document.Serialize(context, args, value.ToUniversalTime());

    /// <inheritdoc />
    public override DateTimeOffset Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var type = context.Reader.GetCurrentBsonType();
        return type switch
        {
            BsonType.Document => _document.Deserialize(context, args).ToUniversalTime(),
            BsonType.Array => _array.Deserialize(context, args).ToUniversalTime(),
            BsonType.String => _string.Deserialize(context, args).ToUniversalTime(),
            BsonType.DateTime => new DateTimeOffset(BsonUtils.ToDateTimeFromMillisecondsSinceEpoch(context.Reader.ReadDateTime()), TimeSpan.Zero),
            _ => throw new FormatException($"Cannot deserialize a DateTimeOffset from BSON type {type}.")
        };
    }
}
