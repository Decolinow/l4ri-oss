using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>A media call is priced by the catalog variant its request names (resolution, audio), and the row keeps the normalized variant.</summary>
public sealed class MediaVariantCostingTests
{
    private const string Tenant = "tenant-1";

    private static PricingCatalog Catalog() => new([PricingCatalog.Parse("""
        {
          "schemaVersion": 1, "provider": "acme", "asOf": "2026-11-01", "currency": "USD",
          "sources": ["https://example.com"],
          "entries": [
            { "id": "clip", "displayName": "Clip", "kind": "video", "status": "verified", "sourceUrl": "https://example.com",
              "prices": { "per_second": 0.1, "per_input_image": 0.01 },
              "variants": [
                { "name": "720p", "prices": { "per_second": 0.2 } },
                { "name": "1080p with audio", "prices": { "per_second": 0.4 } },
                { "name": "1080p without audio", "prices": { "per_second": 0.3 } },
                { "name": "1080p upsampled", "prices": { "per_second": 9 } }
              ] },
            { "id": "pic", "displayName": "Pic", "kind": "image", "status": "verified", "sourceUrl": "https://example.com",
              "prices": { "per_1m_input_tokens": 2, "per_1m_image_output_tokens": 120 },
              "variants": [
                { "name": "1K image", "prices": { "per_image": 0.05 } },
                { "name": "2K image", "prices": { "per_image": 0.1 } },
                { "name": "batch 1K image", "prices": { "per_image": 0.025 } }
              ] }
          ]
        }
        """)]);

    private sealed class Harness
    {
        public InMemoryEmbeddingPricingOverrideStore Overrides { get; } = new();

        public InMemoryGenerationUsageStore Ledger { get; } = new();

        public IGenerationUsageRecorder Recorder { get; }

        public PricingService Pricing { get; }

        public Harness()
        {
            Pricing = new PricingService([], catalog: Catalog(), overrides: Overrides);
            Recorder = new DefaultGenerationUsageRecorder(new DefaultMediaCostService(Pricing), Ledger);
        }

        public async Task<IReadOnlyList<GenerationUsageRecord>> RecordAsync(string kind, string model, MediaUsageMeasure measure, string key)
        {
            await Recorder.RecordAsync(kind, "acme", model, measure, new GenerationUsageAttribution(Tenant, "user-1", IdempotencyKey: key), TestContext.Current.CancellationToken);
            return (await Ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken)).Where(row => row.IdempotencyKey!.StartsWith(key, StringComparison.Ordinal)).ToArray();
        }
    }

    [Theory]
    [InlineData(null, 10, 1.0)]
    [InlineData("720p", 10, 2.0)]
    [InlineData("1080p+audio", 10, 4.0)]
    [InlineData("1080p+no-audio", 10, 3.0)]
    [InlineData("4k", 10, 1.0)]
    [InlineData("1080p", 10, 1.0)]
    public async Task AVideoCallIsPricedByTheVariantItsRequestNamed(string? variant, int seconds, double expected)
    {
        var harness = new Harness();

        var rows = await harness.RecordAsync("video", "clip", new MediaUsageMeasure(Seconds: seconds, InputImages: 0, Variant: variant), "call");

        var row = rows.Single(candidate => candidate.LineItem.Operation == "video:per_second");
        Assert.Equal((decimal)expected, row.LineItem.TotalCost);
        Assert.Equal(variant, row.Variant);
    }

    [Fact]
    public async Task TheAdditiveUnitsOfTheEntryStillApplyToAVariantPrice()
    {
        var harness = new Harness();

        var rows = await harness.RecordAsync("video", "clip", new MediaUsageMeasure(Seconds: 10, InputImages: 2, Variant: "720p"), "call");

        Assert.Equal(2.0m, rows.Single(row => row.LineItem.Operation == "video:per_second").LineItem.TotalCost);
        Assert.Equal(0.02m, rows.Single(row => row.LineItem.Operation == "video:per_input_image").LineItem.TotalCost);
    }

    [Theory]
    [InlineData("1k", 2, 0.10)]
    [InlineData("2k", 2, 0.20)]
    [InlineData("1k+batch", 2, 0.05)]
    public async Task AnImageVariantMovesTheCallFromTokensToThePerImagePriceOfTheVariant(string variant, int images, double expected)
    {
        var harness = new Harness();

        var rows = await harness.RecordAsync("image", "pic", new MediaUsageMeasure(Images: images, InputImages: 0, Megapixels: 1m, Variant: variant), "call");

        var row = Assert.Single(rows);
        Assert.Equal((decimal)expected, row.LineItem.TotalCost);
        Assert.Equal("image:per_image", row.LineItem.Operation);
    }

    [Fact]
    public async Task AnUnknownVariantFallsBackToTheEntryPrice()
    {
        var harness = new Harness();

        var rows = await harness.RecordAsync("image", "pic", new MediaUsageMeasure(Images: 1, InputTokens: 1_000_000, OutputTokens: 0, Variant: "8k"), "call");

        Assert.Equal(2m, rows.Sum(row => row.LineItem.TotalCost));
        Assert.All(rows, row => Assert.Equal("8k", row.Variant));
    }

    [Fact]
    public async Task AnAdministratorOverrideIsNotChangedByTheVariant()
    {
        var harness = new Harness();
        await harness.Overrides.UpsertAsync(
            new EmbeddingPricingOverride(
                Guid.NewGuid(), "acme", "clip", 0m, "USD", DateTimeOffset.UtcNow, "admin", "video", "contract",
                new Dictionary<string, decimal> { [PricingUnits.PerSecond] = 0.5m }),
            TestContext.Current.CancellationToken);

        var rows = await harness.RecordAsync("video", "clip", new MediaUsageMeasure(Seconds: 10, InputImages: 0, Variant: "1080p+audio"), "call");

        Assert.Equal(5m, Assert.Single(rows).LineItem.TotalCost);
    }

    [Fact]
    public async Task AnUnpricedRowKeepsTheVariantOfTheRequest()
    {
        var harness = new Harness();

        var rows = await harness.RecordAsync("video", "unknown-model", new MediaUsageMeasure(Seconds: 10, Variant: "1080p+audio"), "call");

        var row = Assert.Single(rows);
        Assert.True(row.Unpriced);
        Assert.Equal("1080p+audio", row.Variant);
    }

    [Fact]
    public async Task TheRecordingClientNamesTheVariantOfTheRequestOnTheRow()
    {
        var harness = new Harness();
        var capture = new DefaultGenerationUsageCapture(harness.Recorder, null, null, null);
        var client = GenerationCostRecording.Wrap(new Clip(), capture, Tenant);

        await client.GenerateAsync(new VideoGenerationRequest("p", [], 10, GenerateAudio: true, Resolution: "1920x1080"), TestContext.Current.CancellationToken);
        await client.GenerateAsync(new VideoGenerationRequest("p", [], 10, GenerateAudio: false, Resolution: "720p"), TestContext.Current.CancellationToken);

        var rows = (await harness.Ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken))
            .Where(row => row.LineItem.Operation == "video:per_second").ToArray();
        Assert.Equal(["1080p+audio", "720p+no-audio"], rows.Select(row => row.Variant).Order(StringComparer.Ordinal).ToArray());
        // The 720p variant has no audio setting, so a request without audio does not match it and pays the entry price.
        Assert.Equal(4.0m + 1.0m, rows.Sum(row => row.LineItem.TotalCost));
    }

    [Fact]
    public async Task AJobKeepsTheVariantOfItsRequestUntilItsResultIsFetched()
    {
        var harness = new Harness();
        var jobs = new InMemoryGenerationJobLedger();
        var capture = new DefaultGenerationUsageCapture(harness.Recorder, null, null, null, jobs: jobs);
        var client = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)GenerationCostRecording.Wrap(new Clip(), capture, Tenant);

        var handle = await client.SubmitAsync(new VideoGenerationRequest("p", [], 10, GenerateAudio: true, Resolution: "1080p"), cancellationToken: TestContext.Current.CancellationToken);
        var job = await jobs.GetAsync(Tenant, handle.ProviderName, handle.ProviderRequestId, TestContext.Current.CancellationToken);
        Assert.Equal("1080p+audio", job!.Variant);

        // Another instance has no memory of the request: the variant comes back from the ledger.
        var other = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)GenerationCostRecording.Wrap(new Clip(), capture, Tenant);
        await other.GetResultAsync(handle, TestContext.Current.CancellationToken);

        var row = Assert.Single(
            await harness.Ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken),
            candidate => candidate.LineItem.Operation == "video:per_second");
        Assert.Equal("1080p+audio", row.Variant);
        Assert.Equal(4.0m, row.LineItem.TotalCost);
    }

    private sealed class Clip : IVideoGenerationClient, IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>
    {
        public Task<GenerationJobHandle> SubmitAsync(VideoGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobHandle("job-1", "acme", "clip"));

        public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobStatus(GenerationJobState.Completed));

        public Task<VideoGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => GenerateAsync(new VideoGenerationRequest("p", [], 10), cancellationToken);

        public Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoGenerationResult(new GeneratedVideo([1], "video/mp4", request.DurationSeconds, Guid.NewGuid().ToString("N")), "acme", "clip"));
    }
}
