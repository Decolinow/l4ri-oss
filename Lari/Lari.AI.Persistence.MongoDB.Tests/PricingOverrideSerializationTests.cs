using Lari.AI.Core.Billing.Domain;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// Offline checks (no database needed) that a generalised price override survives the BSON round trip the MongoDB store
/// relies on, and that a document written before overrides were generalised still reads back.
/// </summary>
public sealed class PricingOverrideSerializationTests
{
    static PricingOverrideSerializationTests()
        => BsonSerializer.TryRegisterSerializer(new global::MongoDB.Bson.Serialization.Serializers.GuidSerializer(GuidRepresentation.Standard));

    [Fact]
    public void Bson_RoundTripsUnitPricesAndTiers()
    {
        var original = new EmbeddingPricingOverride(
            Guid.NewGuid(), "anthropic", "claude-opus-5-5", 6m, "USD", DateTimeOffset.UtcNow, "admin",
            "chat", "negotiated",
            new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 6m, ["per_1m_output_tokens"] = 30m },
            [new PricingOverrideTier(200_000, new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 12m, ["per_1m_output_tokens"] = 60m })]);

        var read = BsonSerializer.Deserialize<EmbeddingPricingOverride>(original.ToBson());

        Assert.Equal("chat", read.Kind);
        Assert.Equal("negotiated", read.Note);
        Assert.Equal(30m, read.UnitPrices!["per_1m_output_tokens"]);
        Assert.Equal(12m, Assert.Single(read.Tiers!).Prices["per_1m_input_tokens"]);
    }

    [Fact]
    public void Bson_ReadsADocumentWrittenBeforeOverridesWereGeneralised()
    {
        var legacy = new BsonDocument
        {
            ["_id"] = new BsonBinaryData(Guid.NewGuid(), GuidRepresentation.Standard),
            ["Provider"] = "openai",
            ["ModelName"] = "text-embedding-3-small",
            ["PricePer1M"] = "0.5",
            ["Currency"] = "USD",
            ["UpdatedAt"] = DateTime.UtcNow,
            ["UpdatedBy"] = "admin"
        };

        var read = BsonSerializer.Deserialize<EmbeddingPricingOverride>(legacy);

        Assert.Equal(0.5m, read.PricePer1M);
        Assert.Null(read.Kind);
        Assert.Null(read.UnitPrices);
        Assert.Equal("embedding", PricingOverrideMapping.KindOf(read));
    }
}
