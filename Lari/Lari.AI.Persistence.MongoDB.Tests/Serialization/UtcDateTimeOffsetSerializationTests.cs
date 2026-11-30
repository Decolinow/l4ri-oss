using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using System.Runtime.CompilerServices;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Serialization;

/// <summary>
/// Offline checks (no database) of the UTC <see cref="DateTimeOffset"/> serialization: same document shape as the driver's own, always the
/// UTC reading, and documents stored with another offset still read back as the same instant.
/// </summary>
public sealed class UtcDateTimeOffsetSerializationTests
{
    private static readonly DateTimeOffset East = new(2026, 3, 1, 21, 0, 0, 123, TimeSpan.FromHours(9)) ;
    private static readonly DateTimeOffset West = East.ToOffset(TimeSpan.FromHours(-8));

    public UtcDateTimeOffsetSerializationTests() => LariMongoSerialization.Configure();

    public sealed class Doc
    {
        public DateTimeOffset At { get; set; }
        public DateTimeOffset? MaybeAt { get; set; }
    }

    private static BsonDocument Write(DateTimeOffset value)
    {
        var document = new BsonDocument();
        using var writer = new BsonDocumentWriter(document);
        writer.WriteStartDocument();
        writer.WriteName("v");
        UtcDateTimeOffsetSerializer.Instance.Serialize(BsonSerializationContext.CreateRoot(writer), value);
        writer.WriteEndDocument();
        return document["v"].AsBsonDocument;
    }

    private static DateTimeOffset Read(BsonDocument stored)
    {
        var holder = new BsonDocument("v", stored);
        using var reader = new BsonDocumentReader(holder);
        reader.ReadStartDocument();
        reader.ReadName();
        return UtcDateTimeOffsetSerializer.Instance.Deserialize(BsonDeserializationContext.CreateRoot(reader));
    }

    [Fact]
    public void TheSerializer_IsTheOneRegisteredForEveryDateTimeOffsetOfTheProcess()
    {
        Assert.Equal(UtcDateTimeOffsetMode.Global, LariMongoSerialization.DateTimeOffsetMode);
        Assert.IsType<UtcDateTimeOffsetSerializer>(BsonSerializer.LookupSerializer<DateTimeOffset>());
        Assert.IsType<NullableSerializer<DateTimeOffset>>(BsonSerializer.LookupSerializer<DateTimeOffset?>());
        Assert.IsType<UtcDateTimeOffsetSerializer>(((NullableSerializer<DateTimeOffset>)BsonSerializer.LookupSerializer<DateTimeOffset?>()).ValueSerializer);
    }

    [Fact]
    public void TheShape_IsTheDriversOwnDocument_WithDateTimeFirst()
    {
        var stored = Write(East);
        var driversOwn = (BsonDocument)new BsonDocument("v", East.ToUniversalTime().ToBsonDocumentValue())["v"];

        Assert.Equal(["DateTime", "Ticks", "Offset"], stored.Names);
        Assert.Equal(driversOwn, stored);
    }

    [Fact]
    public void AnyOffset_IsWrittenAsTheSameUtcDocument()
    {
        var east = Write(East);
        var west = Write(West);

        Assert.Equal(east, west);
        Assert.Equal(East.UtcTicks, east["Ticks"].AsInt64);
        Assert.Equal(0, east["Offset"].ToInt32());
        Assert.Equal(East.UtcDateTime, east["DateTime"].ToUniversalTime().AddTicks(East.UtcTicks % TimeSpan.TicksPerMillisecond));
    }

    [Fact]
    public void ADocumentStoredWithAnotherOffset_ReadsAsTheSameInstant_AtFullPrecision()
    {
        // What the driver wrote before the serializer existed: Ticks of the local clock reading, Offset in minutes.
        var legacy = new BsonDocument
        {
            { "DateTime", new BsonDateTime(East.UtcDateTime) },
            { "Ticks", East.Ticks },
            { "Offset", 540 }
        };

        var read = Read(legacy);

        Assert.Equal(East, read);
        Assert.Equal(East.UtcTicks, read.UtcTicks);
        Assert.Equal(TimeSpan.Zero, read.Offset);
    }

    [Theory]
    [InlineData(BsonType.String)]
    [InlineData(BsonType.Array)]
    public void TheDriversOtherRepresentations_StillRead(BsonType representation)
    {
        var holder = new BsonDocument();
        using (var writer = new BsonDocumentWriter(holder))
        {
            writer.WriteStartDocument();
            writer.WriteName("v");
            new DateTimeOffsetSerializer(representation).Serialize(BsonSerializationContext.CreateRoot(writer), East);
            writer.WriteEndDocument();
        }

        using var reader = new BsonDocumentReader(holder);
        reader.ReadStartDocument();
        reader.ReadName();
        var read = UtcDateTimeOffsetSerializer.Instance.Deserialize(BsonDeserializationContext.CreateRoot(reader));

        Assert.Equal(East, read);
        Assert.Equal(TimeSpan.Zero, read.Offset);
    }

    [Fact]
    public void ABareDate_ReadsAsUtc()
    {
        var holder = new BsonDocument("v", new BsonDateTime(East.UtcDateTime));
        using var reader = new BsonDocumentReader(holder);
        reader.ReadStartDocument();
        reader.ReadName();

        var read = UtcDateTimeOffsetSerializer.Instance.Deserialize(BsonDeserializationContext.CreateRoot(reader));

        Assert.Equal(new DateTimeOffset(East.UtcDateTime.Ticks - East.UtcDateTime.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero), read);
    }

    [Fact]
    public void ARecord_RoundTripsWithBothMembers_AndNullStaysNull()
    {
        var document = new Doc { At = West, MaybeAt = East }.ToBsonDocument();

        Assert.Equal(West.UtcTicks, document["At"]["Ticks"].AsInt64);
        Assert.Equal(East.UtcTicks, document["MaybeAt"]["Ticks"].AsInt64);

        var read = BsonSerializer.Deserialize<Doc>(document);
        Assert.Equal(West, read.At);
        Assert.Equal(East, read.MaybeAt);
        Assert.Equal(TimeSpan.Zero, read.At.Offset);

        Assert.Null(BsonSerializer.Deserialize<Doc>(new Doc { At = West }.ToBsonDocument()).MaybeAt);
    }

    [Fact]
    public void AFilterValue_IsRenderedInUtc_WhateverTheCallersOffset()
    {
        BsonDocument Render(DateTimeOffset value) => Builders<Doc>.Filter.Gte(d => d.At, value)
            .Render(new RenderArgs<Doc>(BsonSerializer.LookupSerializer<Doc>(), BsonSerializer.SerializerRegistry));

        var east = Render(East);
        var west = Render(West);

        Assert.Equal(east, west);
        Assert.Equal(East.UtcTicks, east["At"]["$gte"]["Ticks"].AsInt64);
        Assert.Equal(0, east["At"]["$gte"]["Offset"].ToInt32());
    }

    [Fact]
    public void TheScopedFallback_GivesTheSameDocument_WithoutTheGlobalRegistration()
    {
        var classMap = new BsonClassMap<Doc>();
        classMap.AutoMap();
        var convention = new LariMongoSerialization.UtcDateTimeOffsetConvention();
        foreach (var member in classMap.DeclaredMemberMaps)
        {
            convention.Apply(member);
        }

        var serializer = new BsonClassMapSerializer<Doc>(classMap.Freeze());
        var document = new BsonDocument();
        using (var writer = new BsonDocumentWriter(document))
        {
            serializer.Serialize(BsonSerializationContext.CreateRoot(writer), new Doc { At = West, MaybeAt = East });
        }

        Assert.Equal(West.UtcTicks, document["At"]["Ticks"].AsInt64);
        Assert.Equal(0, document["At"]["Offset"].ToInt32());
        Assert.Equal(East.UtcTicks, document["MaybeAt"]["Ticks"].AsInt64);
        Assert.Equal(["DateTime", "Ticks", "Offset"], document["At"].AsBsonDocument.Names);
    }

    [Fact]
    public void TheOptOut_IsAnOptionOfConfigure_AndTheFirstCallWins()
    {
        // Configure ran with the defaults for this process: a later call with the option off changes nothing.
        LariMongoSerialization.Configure(new LariMongoSerializationOptions { StoreDateTimeOffsetAsUtc = false });

        Assert.Equal(UtcDateTimeOffsetMode.Global, LariMongoSerialization.DateTimeOffsetMode);
    }
}

internal static class UtcDateTimeOffsetSerializationHost
{
    // The serializer registry is process-global and refuses a replacement once anything looked a type up, and xunit runs the classes of this
    // assembly in parallel, so configure before the first test of any class runs.
    [ModuleInitializer]
    internal static void Configure() => LariMongoSerialization.Configure();
}

internal static class BsonValueExtensions
{
    internal static BsonValue ToBsonDocumentValue(this DateTimeOffset value)
    {
        var document = new BsonDocument();
        using var writer = new BsonDocumentWriter(document);
        writer.WriteStartDocument();
        writer.WriteName("v");
        new DateTimeOffsetSerializer(BsonType.Document).Serialize(BsonSerializationContext.CreateRoot(writer), value);
        writer.WriteEndDocument();
        return document["v"];
    }
}
