using System.Diagnostics.Metrics;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Observability.Application;
using Microsoft.Extensions.AI;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary><c>lari.model.tokens</c> and <c>lari.model.cost</c> carry a <c>purpose</c> from a closed vocabulary, embeddings included.</summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class ModelPurposeMetricsTests
{
    private sealed class FixedPrice(decimal per1M) : IEmbeddingPricingService
    {
        public Task<EmbeddingPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<EmbeddingPricing?>(new EmbeddingPricing(provider, modelId, per1M, "USD"));
    }

    private static readonly string[] Vocabulary = ["chat", "compaction", "embedding", "entity_extraction", "query_expansion", "reranking", "memory_graph_extraction", "memory_graph_verification", "vision"];

    private static List<(string Name, double Value, Dictionary<string, string> Tags)> Capture(string provider, Action action)
    {
        var seen = new List<(string, double, Dictionary<string, string>)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name.StartsWith("lari.model.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = new Dictionary<string, string>();
            foreach (var tag in tags) map[tag.Key] = tag.Value?.ToString() ?? string.Empty;
            if (map.TryGetValue("provider", out var p) && p == provider)
            {
                lock (seen) seen.Add((instrument.Name, value, map));
            }
        }

        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.Start();
        action();
        return seen;
    }

    [Theory]
    [InlineData(EmbeddingUsagePurpose.ChatCompletion, "chat")]
    [InlineData(EmbeddingUsagePurpose.ContextSummarization, "compaction")]
    [InlineData(EmbeddingUsagePurpose.EntityExtraction, "entity_extraction")]
    [InlineData(EmbeddingUsagePurpose.QueryExpansion, "query_expansion")]
    [InlineData(EmbeddingUsagePurpose.Reranking, "reranking")]
    [InlineData(EmbeddingUsagePurpose.MemoryGraphExtraction, "memory_graph_extraction")]
    [InlineData(EmbeddingUsagePurpose.MemoryGraphVerification, "memory_graph_verification")]
    [InlineData(EmbeddingUsagePurpose.ImageAnalysis, "vision")]
    [InlineData(EmbeddingUsagePurpose.RagIngest, "embedding")]
    [InlineData(EmbeddingUsagePurpose.RagSearch, "embedding")]
    [InlineData(EmbeddingUsagePurpose.MemoryWrite, "embedding")]
    [InlineData(EmbeddingUsagePurpose.MemorySearch, "embedding")]
    [InlineData(EmbeddingUsagePurpose.Chunking, "embedding")]
    [InlineData(EmbeddingUsagePurpose.GenerationUnpriced, "embedding")]
    public void EveryLedgerPurposeMapsIntoTheClosedVocabulary(EmbeddingUsagePurpose purpose, string expected)
    {
        Assert.Equal(expected, ModelPurpose.From(purpose));
        Assert.Contains(ModelPurpose.From(purpose), Vocabulary);
    }

    [Fact]
    public void ASupportingCallCarriesItsPurpose_AndTheDefaultIsChat()
    {
        var provider = "purpose-" + Guid.NewGuid().ToString("N")[..8];
        var telemetry = new ModelCallTelemetry();

        var seen = Capture(provider, () =>
        {
            telemetry.RecordSupportingUsage(provider, "m", new UsageDetails { InputTokenCount = 10 }, 0.5m, "usd", unpriced: false, ModelPurpose.Reranking);
            telemetry.RecordSupportingUsage(provider, "m", new UsageDetails { InputTokenCount = 4 }, null, null, unpriced: false);
        });

        Assert.Contains(seen, m => m.Name == "lari.model.tokens" && m.Value == 10 && m.Tags["purpose"] == "reranking");
        Assert.Contains(seen, m => m.Name == "lari.model.cost" && m.Value == 0.5 && m.Tags["purpose"] == "reranking" && m.Tags["currency"] == "USD");
        Assert.Contains(seen, m => m.Name == "lari.model.tokens" && m.Value == 4 && m.Tags["purpose"] == "chat");
        Assert.All(seen, m => Assert.Contains(m.Tags["purpose"], Vocabulary));
    }

    [Fact]
    public async Task AnEmbeddingIsReportedAsTokensAndCostWithPurposeEmbedding()
    {
        var provider = "purpose-" + Guid.NewGuid().ToString("N")[..8];
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(new InMemoryEmbeddingUsageStore()), pricing: new FixedPrice(0.1m));

        var seen = Capture(provider, () =>
            tracker.TrackAsync(EmbeddingUsagePurpose.RagIngest, "tenant-a", 2_000_000, moduleName: provider, model: "emb")
                .AsTask().GetAwaiter().GetResult());

        Assert.Contains(seen, m => m.Name == "lari.model.tokens" && m.Value == 2_000_000 && m.Tags["direction"] == "input" && m.Tags["purpose"] == "embedding");
        Assert.Contains(seen, m => m.Name == "lari.model.cost" && m.Value == 0.2 && m.Tags["purpose"] == "embedding");
        Assert.DoesNotContain(seen, m => m.Tags.ContainsKey("tenant"));
    }
}
