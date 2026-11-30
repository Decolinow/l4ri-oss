using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Billing;

public sealed class GenerationUsageRecordTests
{
    [Fact]
    public void NewFieldsDefaultToNullAndUnitsAcceptAFraction()
    {
        var record = new GenerationUsageRecord(
            Guid.NewGuid(), "t", new GenerationUsageLineItem("image", "p", 1, 2m, 2m), UserId: "u1", AgentId: "a1");

        Assert.Null(record.ModelId);
        Assert.Null(record.RunId);
        Assert.Null(record.IdempotencyKey);

        var fractional = new GenerationUsageLineItem("video", "p", 0.7m, 10m, 7m);
        Assert.Equal(0.7m, fractional.Units);

        var full = new GenerationUsageRecord(
            Guid.NewGuid(), "t", fractional, ModelId: "m1", RunId: "r1", IdempotencyKey: "k1");
        Assert.Equal("m1", full.ModelId);
        Assert.Equal("r1", full.RunId);
        Assert.Equal("k1", full.IdempotencyKey);
    }

    [Fact]
    public void AStoredRowWithIntegerUnitsDeserializesToTheSameValue()
    {
        const string stored = """{"Operation":"image","ProviderName":"p","Units":3,"UnitCost":1,"TotalCost":3,"Currency":"USD"}""";

        var item = JsonSerializer.Deserialize<GenerationUsageLineItem>(stored);

        Assert.NotNull(item);
        Assert.Equal(3m, item.Units);

        var roundTrip = JsonSerializer.Deserialize<GenerationUsageLineItem>(JsonSerializer.Serialize(item));
        Assert.Equal(item, roundTrip);
    }
}
