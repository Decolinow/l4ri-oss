using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using ImageGenerationRequest = Lari.AI.Core.Generation.Domain.ImageGenerationRequest;
using ImageGenerationResult = Lari.AI.Core.Generation.Domain.ImageGenerationResult;
using GeneratedImage = Lari.AI.Core.Generation.Domain.GeneratedImage;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// Media costing: every generation kind is priced through the same override-first resolver as chat and embeddings, so
/// an administrator's price changes the recorded cost, and reverting restores the catalog price. Each kind records the
/// exact cost with the catalog price, then with an override, then after the override is deleted.
/// </summary>
public sealed class MediaCostingTests
{
    private const string Tenant = "tenant-1";

    private static PricingCatalog Catalog() => new([PricingCatalog.Parse("""
        {
          "schemaVersion": 1, "provider": "acme", "aliases": ["acme-media"], "asOf": "2026-11-01", "currency": "USD",
          "sources": ["https://example.com"],
          "entries": [
            { "id": "pic", "displayName": "Pic", "kind": "image", "status": "verified", "prices": { "per_image": 0.04 }, "sourceUrl": "https://example.com" },
            { "id": "tokpic", "displayName": "Token pic", "kind": "image", "status": "verified",
              "prices": { "per_1m_input_tokens": 1, "per_1m_image_output_tokens": 30 }, "sourceUrl": "https://example.com" },
            { "id": "talk", "displayName": "Talk", "kind": "speech", "status": "verified", "prices": { "per_1k_characters": 0.3 }, "sourceUrl": "https://example.com" },
            { "id": "hear", "displayName": "Hear", "kind": "transcription", "status": "verified", "prices": { "per_minute": 0.006 }, "sourceUrl": "https://example.com" },
            { "id": "clip", "displayName": "Clip", "kind": "video", "status": "verified", "prices": { "per_second": 0.5 }, "sourceUrl": "https://example.com" },
            { "id": "avi", "displayName": "Avi", "kind": "avatar", "status": "verified", "prices": { "per_second": 0.1 }, "sourceUrl": "https://example.com" },
            { "id": "mystery", "displayName": "Mystery", "kind": "image", "status": "unverified", "unverifiedReason": "page unreachable", "prices": {}, "sourceUrl": "https://example.com" }
          ]
        }
        """)]);

    private sealed class Harness
    {
        public InMemoryEmbeddingPricingOverrideStore Overrides { get; } = new();

        public InMemoryGenerationUsageStore Ledger { get; } = new();

        public IMediaCostService Costs { get; }

        public IGenerationUsageRecorder Recorder { get; }

        public Harness(PricingCatalog? catalog = null)
        {
            var pricing = new PricingService([], catalog: catalog ?? Catalog(), overrides: Overrides);
            Costs = new DefaultMediaCostService(pricing);
            Recorder = new DefaultGenerationUsageRecorder(Costs, Ledger);
        }

        public async Task<MediaCostResult> RecordAsync(string kind, string provider, string model, MediaUsageMeasure measure, string runId)
            => await Recorder.RecordAsync(
                kind, provider, model, measure,
                new GenerationUsageAttribution(Tenant, "user-1", RunId: runId, IdempotencyKey: runId),
                TestContext.Current.CancellationToken);

        public async Task<decimal> LedgerTotalAsync(string runId)
            => (await Ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken))
                .Where(record => record.RunId == runId).Sum(record => record.LineItem.TotalCost);

        public async Task<EmbeddingPricingOverride> SetOverrideAsync(string provider, string model, string kind, Dictionary<string, decimal> prices)
        {
            var value = new EmbeddingPricingOverride(
                Guid.NewGuid(), provider, model, prices.GetValueOrDefault(PricingUnits.Per1MInputTokens), "USD",
                DateTimeOffset.UtcNow, "admin", kind, "negotiated", prices);
            await Overrides.UpsertAsync(value, TestContext.Current.CancellationToken);
            return value;
        }

        public Task RevertAsync(EmbeddingPricingOverride value) => Overrides.DeleteAsync(value.Id, TestContext.Current.CancellationToken);
    }

    /// <summary>Records one call with the catalog price, with an override and after the revert; returns the three recorded totals.</summary>
    private static async Task<decimal[]> CatalogOverrideRevertAsync(
        string kind, string provider, string model, MediaUsageMeasure measure, Dictionary<string, decimal> overridePrices)
    {
        var harness = new Harness();
        var catalog = await harness.RecordAsync(kind, provider, model, measure, "catalog");
        var value = await harness.SetOverrideAsync(provider, model, kind, overridePrices);
        var overridden = await harness.RecordAsync(kind, provider, model, measure, "override");
        await harness.RevertAsync(value);
        var reverted = await harness.RecordAsync(kind, provider, model, measure, "reverted");
        Assert.True(catalog.IsPriced && overridden.IsPriced && reverted.IsPriced);
        return [await harness.LedgerTotalAsync("catalog"), await harness.LedgerTotalAsync("override"), await harness.LedgerTotalAsync("reverted")];
    }

    [Fact]
    public async Task ImageIsCostedPerImageAndAnOverrideChangesTheRecordedCost()
        => Assert.Equal(
            [0.12m, 0.27m, 0.12m],
            await CatalogOverrideRevertAsync("image", "acme", "pic", new MediaUsageMeasure(Images: 3, InputImages: 0), new() { [PricingUnits.PerImage] = 0.09m }));

    [Fact]
    public async Task TokenPricedImageIsCostedFromInputAndImageOutputTokens()
    {
        var measure = new MediaUsageMeasure(Images: 1, InputImages: 0, InputTokens: 1_000, OutputTokens: 2_000);
        var totals = await CatalogOverrideRevertAsync(
            "image", "acme", "tokpic", measure,
            new() { [PricingUnits.Per1MInputTokens] = 2m, [PricingUnits.Per1MImageOutputTokens] = 60m });

        // 1,000 x $1/1M + 2,000 x $30/1M = 0.061; the override doubles both rates.
        Assert.Equal([0.061m, 0.122m, 0.061m], totals);
    }

    [Fact]
    public async Task SpeechIsCostedPerThousandCharacters()
        => Assert.Equal(
            [0.75m, 1.25m, 0.75m],
            await CatalogOverrideRevertAsync(
                "speech", "acme", "talk",
                GenerationUsageMeasures.ForSpeech(new SpeechSynthesisResult("k", "audio/wav", "acme", "talk", Usage: new GenerationUsage(Characters: 2_500))),
                new() { [PricingUnits.Per1KCharacters] = 0.5m }));

    [Fact]
    public async Task TranscriptionIsCostedPerAudioDurationAndAnOverrideMayChangeTheUnit()
        => Assert.Equal(
            [0.009m, 0.09m, 0.009m],
            // 90 s: catalog $0.006 per minute = 0.009; the override prices per second ($0.001 x 90) and replaces the catalog unit.
            await CatalogOverrideRevertAsync("transcription", "acme", "hear", GenerationUsageMeasures.ForTranscription(90), new() { [PricingUnits.PerSecond] = 0.001m }));

    [Fact]
    public async Task VideoIsCostedPerSecond()
        => Assert.Equal(
            [5m, 7.5m, 5m],
            await CatalogOverrideRevertAsync(
                "video", "acme", "clip",
                GenerationUsageMeasures.ForVideo(new GeneratedVideo([1], "video/mp4", 10)),
                new() { [PricingUnits.PerSecond] = 0.75m }));

    [Fact]
    public async Task AvatarIsCostedPerSecondAndAnOverrideMayPriceByTheMinute()
        => Assert.Equal(
            [3m, 1.5m, 3m],
            await CatalogOverrideRevertAsync(
                "avatar", "acme", "avi",
                GenerationUsageMeasures.ForAvatar(new GeneratedTalkingAvatar([1], "video/mp4", 30)),
                new() { [PricingUnits.PerMinute] = 3m }));

    [Fact]
    public async Task AnOverrideThatHasNoUsableUnitFailsVisiblyInsteadOfFallingBackToTheCatalog()
    {
        var harness = new Harness();
        // A row stored before units were checked: per second cannot be computed from an image result.
        await harness.SetOverrideAsync("acme", "pic", "image", new() { [PricingUnits.PerSecond] = 0.02m });

        var result = await harness.RecordAsync("image", "acme", "pic", new MediaUsageMeasure(Images: 1, InputImages: 0), "r1");

        Assert.False(result.IsPriced);
        Assert.Contains("no unit", result.UnpricedReason);
        // No cost is recorded: the call is one unpriced row with the reason, whose cost is unknown and whose sum is zero.
        var row = Assert.Single(await harness.Ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(row.Unpriced);
        Assert.Null(row.Cost);
        Assert.Contains("no unit", row.UnpricedReason);
    }

    [Fact]
    public async Task AFalImageModelPricedPerMegapixelIsBilledOnThePixelsOfTheResult()
    {
        var harness = new Harness(PricingCatalog.Embedded);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="); // 1 x 1 pixel
        var sized = new ImageGenerationResult([new GeneratedImage(png, "image/png", Width: 1024, Height: 1024)], "fal", "fal-ai/flux/dev");
        var price = PricingCatalog.Embedded.GetUnitPrice("fal", "fal-ai/flux/dev", PricingUnits.PerMegapixel)!.Value;

        var priced = await harness.RecordAsync("image", "fal", "fal-ai/flux/dev", GenerationUsageMeasures.ForImages(sized), "r-mp");
        var unknownSize = await harness.RecordAsync("image", "fal", "fal-ai/flux/dev", GenerationUsageMeasures.ForImages(new ImageGenerationResult([new GeneratedImage([1, 2], "image/png")], "fal")), "r-mp2");

        Assert.True(priced.IsPriced);
        Assert.Equal(Math.Round(1.048576m * price, 8), priced.Cost!.TotalCost);
        Assert.Equal(priced.Cost.TotalCost, await harness.LedgerTotalAsync("r-mp"));
        Assert.False(unknownSize.IsPriced);
        Assert.Contains("pixel size", unknownSize.UnpricedReason);
    }

    [Fact]
    public async Task UnknownAndUnverifiedModelsAreNeverRecordedAsFree()
    {
        var harness = new Harness();
        var measure = new MediaUsageMeasure(Images: 1, InputImages: 0);

        Assert.False((await harness.RecordAsync("image", "acme", "mystery", measure, "r1")).IsPriced);
        Assert.False((await harness.RecordAsync("image", "acme", "nope", measure, "r2")).IsPriced);
        Assert.False((await harness.RecordAsync("image", "acme", null!, measure, "r3")).IsPriced);

        // Each call is kept as an unpriced row (unknown cost, never a free one); none carries a cost.
        var rows = await harness.Ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => { Assert.True(row.Unpriced); Assert.Null(row.Cost); Assert.Equal(0m, row.LineItem.TotalCost); });
        Assert.Equal(0m, (await harness.Ledger.SumAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken)).Sum(total => total.TotalCost));
    }

    [Fact]
    public async Task AnUnreportedQuantityMakesTheCallUnpricedNotFree()
    {
        var harness = new Harness();

        var result = await harness.RecordAsync("video", "acme", "clip", new MediaUsageMeasure(), "r1");

        Assert.False(result.IsPriced);
        Assert.Contains("duration", result.UnpricedReason);
    }

    [Fact]
    public async Task ProviderAliasAndVendorPrefixMatchLikeChatPricing()
    {
        var harness = new Harness();
        await harness.SetOverrideAsync("acme-media", "vendor/pic", "image", new() { [PricingUnits.PerImage] = 0.5m });

        var result = await harness.Costs.CostAsync("image", "acme", "pic", new MediaUsageMeasure(Images: 2, InputImages: 0), TestContext.Current.CancellationToken);

        Assert.Equal(1m, result.Cost!.TotalCost);
        Assert.Equal(PricingSources.Override, result.Cost.Source);
    }

    [Fact]
    public async Task InferenceProfilePrefixesAreIdentityAndTheExactIdWins()
    {
        var harness = new Harness();
        var measure = new MediaUsageMeasure(Images: 1, InputImages: 0);
        await harness.SetOverrideAsync("acme", "us.pic", "image", new() { [PricingUnits.PerImage] = 9m });

        // The geographic profile is another model: the bare id keeps its catalog price.
        Assert.Equal(0.04m, (await harness.Costs.CostAsync("image", "acme", "pic", measure, TestContext.Current.CancellationToken)).Cost!.TotalCost);
        Assert.Equal(9m, (await harness.Costs.CostAsync("image", "acme", "us.pic", measure, TestContext.Current.CancellationToken)).Cost!.TotalCost);

        await harness.SetOverrideAsync("acme", "pic", "image", new() { [PricingUnits.PerImage] = 1m });
        await harness.SetOverrideAsync("acme", "x/pic", "image", new() { [PricingUnits.PerImage] = 2m });
        Assert.Equal(1m, (await harness.Costs.CostAsync("image", "acme", "pic", measure, TestContext.Current.CancellationToken)).Cost!.TotalCost);
    }

    [Fact]
    public async Task ModelIdsThatShareTheirLastPathSegmentDoNotMatchEachOther()
    {
        var harness = new Harness();
        var measure = new MediaUsageMeasure(Seconds: 10);
        await harness.SetOverrideAsync("fal", "alibaba/wan-3.0/image-to-video", "video", new() { [PricingUnits.PerSecond] = 1m });

        var other = await harness.Costs.CostAsync("video", "fal", "alibaba/wan-3.0-prime/image-to-video", measure, TestContext.Current.CancellationToken);
        var same = await harness.Costs.CostAsync("video", "fal", "alibaba/wan-3.0/image-to-video", measure, TestContext.Current.CancellationToken);

        Assert.False(other.IsPriced);
        Assert.Equal(10m, same.Cost!.TotalCost);
    }

    [Fact]
    public async Task RecordingTheSameJobTwiceWritesEachRowOnce()
    {
        var harness = new Harness();
        var measure = new MediaUsageMeasure(Images: 1, InputImages: 0, InputTokens: 1_000, OutputTokens: 1_000);

        await harness.RecordAsync("image", "acme", "tokpic", measure, "job-1");
        await harness.RecordAsync("image", "acme", "tokpic", measure, "job-1");

        Assert.Equal(2, (await harness.Ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken)).Count);
    }

    [Theory]
    [InlineData("elevenlabs", "eleven_flash_v2_5", "speech", 1_000, 0.04)]
    [InlineData("elevenlabs-media", "eleven_flash_v2_5", "speech", 1_000, 0.04)]
    [InlineData("openai-speech", "gpt-4o-mini-tts", "speech", 0, 0)]
    [InlineData("runway", "act_two", "video", 10, 0.5)]
    [InlineData("runway-media", "bria_fibo_1_5", "image", 2, 0.1)]
    [InlineData("google-veo", "imagen-3.0-generate-002", "image", 1, 0.04)]
    [InlineData("fal", "alibaba/wan-3.0/image-to-video", "video", 4, 0.2)]
    public async Task TheNamesRealClientsReportResolveToTheBundledCatalog(string provider, string model, string kind, int quantity, double expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new Harness(PricingCatalog.Embedded);
        var measure = kind switch
        {
            "speech" when model == "gpt-4o-mini-tts" => new MediaUsageMeasure(InputTokens: 1_000_000, OutputTokens: 0),
            "speech" => new MediaUsageMeasure(Characters: quantity),
            "video" => new MediaUsageMeasure(Seconds: quantity, InputImages: 1),
            _ => new MediaUsageMeasure(Images: quantity, InputImages: 0)
        };

        var result = await harness.Costs.CostAsync(kind, provider, model, measure, ct);

        Assert.True(result.IsPriced, result.UnpricedReason);
        Assert.Equal(model == "gpt-4o-mini-tts" ? 0.6m : (decimal)expected, result.Cost!.TotalCost);

        // And an override on the same pair changes it, whichever alias the client used.
        await harness.SetOverrideAsync(provider, model, kind, kind == "video"
            ? new() { [PricingUnits.PerSecond] = 1m }
            : kind == "speech" && model == "gpt-4o-mini-tts"
                ? new() { [PricingUnits.Per1MInputTokens] = 3m }
                : kind == "speech" ? new() { [PricingUnits.Per1KCharacters] = 1m } : new() { [PricingUnits.PerImage] = 1m });
        var overridden = await harness.Costs.CostAsync(kind, provider, model, measure, ct);
        Assert.Equal(PricingSources.Override, overridden.Cost!.Source);
        Assert.NotEqual(result.Cost.TotalCost, overridden.Cost.TotalCost);
    }

    [Fact]
    public async Task APriceOverrideThroughAFakeImageClientInAnAgentToolChangesTheRecordedLedgerCost()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new Harness();
        var images = new FakeImageClient();
        var run = 0;

        async Task<string> GenerateImage(string prompt, int count, CancellationToken token)
        {
            var result = await images.GenerateAsync(new ImageGenerationRequest(prompt, [], Count: count), token);
            var cost = await harness.Recorder.RecordAsync(
                "image", result.ProviderName, result.ModelId, GenerationUsageMeasures.ForImages(result),
                new GenerationUsageAttribution(Tenant, "user-1", AgentId: "artist", RunId: $"run-{run}", IdempotencyKey: $"run-{run}"),
                token);
            return cost.IsPriced ? $"{result.Images.Count} images, cost {cost.Cost!.TotalCost}" : $"unpriced: {cost.UnpricedReason}";
        }

        var tool = AIFunctionFactory.Create(GenerateImage, "generate_image");
        async Task RunAgentAsync()
        {
            run++;
            var model = new Mock<IChatClient>();
            model.SetupSequence(client => client.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call-1", "generate_image", new Dictionary<string, object?> { ["prompt"] = "a cat", ["count"] = 2 })])))
                .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
            using var agent = new FunctionInvokingChatClient(model.Object);
            var response = await agent.GetResponseAsync([new ChatMessage(ChatRole.User, "draw")], new ChatOptions { Tools = [tool] }, ct);
            Assert.Equal("done", response.Text);
        }

        await RunAgentAsync();
        var value = await harness.SetOverrideAsync("acme", "pic", "image", new() { [PricingUnits.PerImage] = 0.09m });
        await RunAgentAsync();
        await harness.RevertAsync(value);
        await RunAgentAsync();

        Assert.Equal([0.08m, 0.18m, 0.08m], [await harness.LedgerTotalAsync("run-1"), await harness.LedgerTotalAsync("run-2"), await harness.LedgerTotalAsync("run-3")]);
        var row = Assert.Single(await harness.Ledger.ListAsync(Tenant, cancellationToken: ct), record => record.RunId == "run-2");
        Assert.Equal(("image:per_image", 2m, 0.09m, "pic", "artist"), (row.LineItem.Operation, row.LineItem.Units, row.LineItem.UnitCost, row.ModelId, row.AgentId));
    }

    [Fact]
    public async Task TheRegisteredRecorderReadsTheOverrideStoreOfTheContainerAndTheBundledCatalog()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariCoreBillingServices(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Lari:Billing:PricingOverridesCacheSeconds"] = "0" }).Build());
        await using var provider = services.BuildServiceProvider();
        var recorder = provider.GetRequiredService<IGenerationUsageRecorder>();
        var overrides = provider.GetRequiredService<IEmbeddingPricingOverrideStore>();
        var ledger = provider.GetRequiredService<IGenerationUsageStore>();
        var measure = new MediaUsageMeasure(Seconds: 10, InputImages: 0);
        GenerationUsageAttribution Who(string key) => new(Tenant, IdempotencyKey: key);

        var catalog = await recorder.RecordAsync("video", "runway", "gen4.5", measure, Who("a"), ct);
        var value = new EmbeddingPricingOverride(Guid.NewGuid(), "runway-media", "gen4.5", 0m, "USD", DateTimeOffset.UtcNow, "admin", "video", "contract", new Dictionary<string, decimal> { [PricingUnits.PerSecond] = 0.2m });
        await overrides.UpsertAsync(value, ct);
        var overridden = await recorder.RecordAsync("video", "runway", "gen4.5", measure, Who("b"), ct);
        await overrides.DeleteAsync(value.Id, ct);
        var reverted = await recorder.RecordAsync("video", "runway", "gen4.5", measure, Who("c"), ct);

        Assert.Equal([1.2m, 2m, 1.2m], [catalog.Cost!.TotalCost, overridden.Cost!.TotalCost, reverted.Cost!.TotalCost]);
        Assert.Equal(3, (await ledger.ListAsync(Tenant, cancellationToken: ct)).Count);
    }

    private sealed class FakeImageClient : IImageGenerationClient
    {
        public Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new ImageGenerationResult(
                Enumerable.Range(0, request.Count).Select(_ => new GeneratedImage([1, 2, 3], "image/png")).ToArray(),
                "acme-media",
                "pic"));
    }
}
