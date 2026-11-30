using System.Text.Json;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Persistence.MongoDB.Identity;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// Offline checks (no database needed) that the documents the MongoDB,
/// PostgreSQL and Redis settings adapters write round-trip the presentation
/// settings and that documents written before the field existed read back
/// with the defaults.
/// </summary>
public sealed class SystemSettingsSerializationTests
{
    private static LariSystemSettings Sample() => LariSystemSettings.CreateDefault("tenant-a") with
    {
        Presentation = TenantPresentationSettings.Create("pt-BR", "BRL", "America/Sao_Paulo")
    };

    [Fact]
    public void Json_RoundTripsPresentation()
    {
        var json = JsonSerializer.Serialize(Sample());
        var loaded = JsonSerializer.Deserialize<LariSystemSettings>(json)!;

        Assert.Equal("pt-BR", loaded.Presentation.Locale);
        Assert.Equal("BRL", loaded.Presentation.Currency);
        Assert.Equal("America/Sao_Paulo", loaded.Presentation.TimeZone);
    }

    [Fact]
    public void Json_DocumentWithoutPresentationReadsBackWithDefaults()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(Sample()));
        var legacy = document.RootElement.EnumerateObject()
            .Where(property => property.Name != nameof(LariSystemSettings.Presentation))
            .ToDictionary(property => property.Name, property => property.Value.Clone());

        var loaded = JsonSerializer.Deserialize<LariSystemSettings>(JsonSerializer.Serialize(legacy))!;

        Assert.Equal(new TenantPresentationSettings(), loaded.Presentation);
    }

    [Fact]
    public void Bson_RoundTripsPresentation()
    {
        var loaded = BsonSerializer.Deserialize<LariSystemSettings>(Sample().ToBson());

        Assert.Equal("pt-BR", loaded.Presentation.Locale);
        Assert.Equal("BRL", loaded.Presentation.Currency);
        Assert.Equal("America/Sao_Paulo", loaded.Presentation.TimeZone);
    }

    [Fact]
    public void Bson_DocumentWithoutPresentationReadsBackWithDefaults()
    {
        var document = Sample().ToBsonDocument();
        document.Remove(nameof(LariSystemSettings.Presentation));

        var loaded = BsonSerializer.Deserialize<LariSystemSettings>(document);

        Assert.Equal(new TenantPresentationSettings(), loaded.Presentation);
    }
}
