using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Generation;

/// <summary>
/// A generation call is checked against the budgets with its estimated cost, and the estimate is held while the provider works: a call
/// that would cross the limit is refused before it is sent, and two parallel calls cannot spend the same room.
/// </summary>
public sealed class GenerationEstimateReservationTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PricingCatalog Catalog() => new([PricingCatalog.Parse("""
        {
          "schemaVersion": 1, "provider": "acme", "aliases": ["acme-media"], "asOf": "2026-11-01", "currency": "USD",
          "sources": ["https://example.com"],
          "entries": [
            { "id": "pic", "displayName": "Pic", "kind": "image", "status": "verified", "prices": { "per_image": 0.04 }, "sourceUrl": "https://example.com" },
            { "id": "clip", "displayName": "Clip", "kind": "video", "status": "verified", "prices": { "per_second": 0.5 }, "sourceUrl": "https://example.com" },
            { "id": "megapix", "displayName": "Megapix", "kind": "image", "status": "verified", "prices": { "per_megapixel": 0.04 }, "sourceUrl": "https://example.com" }
          ]
        }
        """)]);

    private sealed class Harness
    {
        private readonly InMemoryBudgetStore _budgetStore = new();

        public InMemoryGenerationUsageStore Ledger { get; } = new();

        public BudgetService Budgets { get; }

        public DefaultGenerationUsageCapture Capture { get; }

        public Harness(decimal limit)
        {
            _budgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), Tenant, Limit: limit, Period: BudgetPeriod.Monthly), Ct).AsTask().GetAwaiter().GetResult();
            Budgets = new BudgetService(
                _budgetStore, new InMemoryEmbeddingUsageStore(), generationUsageStore: Ledger, usageCacheTtl: TimeSpan.Zero,
                reservationStore: new InMemoryBudgetReservationStore());
            var costs = new DefaultMediaCostService(new PricingService([], catalog: Catalog()));
            Capture = new DefaultGenerationUsageCapture(
                new DefaultGenerationUsageRecorder(costs, Ledger), budgets: Budgets, costs: costs);
        }

        public IImageGenerationClient Image(IImageGenerationClient inner, string? model = "pic")
            => GenerationCostRecording.Wrap(inner, Capture, Tenant, providerName: "acme-media", defaultModelId: model);

        public IVideoGenerationClient Video(IVideoGenerationClient inner)
            => GenerationCostRecording.Wrap(inner, Capture, Tenant, providerName: "acme-media", defaultModelId: "clip");
    }

    private sealed class FakeImage : IImageGenerationClient
    {
        private readonly TaskCompletionSource? _gate;

        public FakeImage(TaskCompletionSource? gate = null) => _gate = gate;

        public int Calls => Volatile.Read(ref _calls);

        private int _calls;

        public async Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            if (_gate is not null) await _gate.Task.WaitAsync(cancellationToken);
            return new ImageGenerationResult(
                Enumerable.Range(0, request.Count).Select(_ => new GeneratedImage([1], "image/png")).ToArray(), "acme-media", "pic");
        }
    }

    private sealed class FakeVideo : IVideoGenerationClient
    {
        public int Calls { get; private set; }

        public Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new VideoGenerationResult(new GeneratedVideo([1], "video/mp4", request.DurationSeconds), "acme-media", "clip"));
        }
    }

    [Fact]
    public async Task ACallWhoseEstimateCrossesTheLimitIsRefusedBeforeTheProviderIsCalled()
    {
        var harness = new Harness(limit: 0.05m);
        var inner = new FakeImage();

        // Two images at 0.04 is 0.08, above the 0.05 limit, though nothing was spent yet.
        var refused = await Assert.ThrowsAsync<LariException>(() => harness.Image(inner).GenerateAsync(new ImageGenerationRequest("cat", [], Count: 2), Ct));

        Assert.Equal(LariErrorCategory.BudgetExceeded, refused.Category);
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task AVideoIsEstimatedFromItsSeconds()
    {
        var harness = new Harness(limit: 1m);
        var inner = new FakeVideo();

        await Assert.ThrowsAsync<LariException>(() => harness.Video(inner).GenerateAsync(new VideoGenerationRequest("clip", [], DurationSeconds: 4), Ct));
        await harness.Video(inner).GenerateAsync(new VideoGenerationRequest("clip", [], DurationSeconds: 1), Ct);

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task TwoParallelCallsWithRoomForOneAdmitOnlyOne_AndTheHoldIsGivenBack()
    {
        var harness = new Harness(limit: 0.05m);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new FakeImage(gate);
        var client = harness.Image(inner);
        var request = new ImageGenerationRequest("cat", [], Count: 1);

        var first = client.GenerateAsync(request, Ct);
        var second = await Assert.ThrowsAsync<LariException>(() => client.GenerateAsync(request, Ct));
        Assert.Equal(LariErrorCategory.BudgetExceeded, second.Category);
        Assert.Equal(1, inner.Calls);

        gate.SetResult();
        await first;

        // The call is recorded (0.04) and its hold is gone: the room left is the limit minus the recorded cost, not minus both.
        var headroom = await harness.Budgets.GetHeadroomAsync(Tenant, null, null, Ct);
        Assert.Equal(0.01m, headroom.Usd);
    }

    [Fact]
    public async Task ACallWithoutAnEstimateIsOnlyGated()
    {
        var harness = new Harness(limit: 0.05m);
        var inner = new FakeImage();

        // No model is known, so the call cannot be priced before it is sent: the old gate lets it through (nothing is spent yet).
        await harness.Image(inner, model: null).GenerateAsync(new ImageGenerationRequest("cat", [], Count: 2), Ct);

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task APricePerMegapixelCannotBeEstimatedAndOnlyGates()
    {
        var harness = new Harness(limit: 0.01m);
        var inner = new FakeImage();

        await harness.Image(inner, model: "megapix").GenerateAsync(new ImageGenerationRequest("cat", [], Count: 1), Ct);

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public void TheConfiguredModelIsReadByKindWithAFallbackToTheGenericKey()
    {
        var config = new Dictionary<string, string> { ["Model"] = "general", ["ImageModel"] = " img " };

        Assert.Equal("img", GenerationCostRecording.ConfiguredModel(config, "image"));
        Assert.Equal("general", GenerationCostRecording.ConfiguredModel(config, "video"));
        Assert.Null(GenerationCostRecording.ConfiguredModel(new Dictionary<string, string>(), "speech"));
        Assert.Equal("avatar_v", GenerationCostRecording.ConfiguredModel(new Dictionary<string, string> { ["Engine"] = "avatar_v" }, "avatar"));
    }
}
