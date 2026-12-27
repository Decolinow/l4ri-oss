using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Generation;

/// <summary>
/// The cost-recording decorators of the generation clients: a successful call writes one priced ledger row with the caller's
/// tenant, user, session, run and agent; a failure, a cancellation or a duplicate writes nothing; a cost failure never fails the
/// generation; a call without a price is recorded as unpriced; and a wrapper keeps the optional capabilities of its inner client.
/// </summary>
public sealed class GenerationCostRecordingTests
{
    private const string Tenant = "tenant-1";

    private static PricingCatalog Catalog() => new([PricingCatalog.Parse("""
        {
          "schemaVersion": 1, "provider": "acme", "aliases": ["acme-media"], "asOf": "2026-11-01", "currency": "USD",
          "sources": ["https://example.com"],
          "entries": [
            { "id": "pic", "displayName": "Pic", "kind": "image", "status": "verified", "prices": { "per_image": 0.04 }, "sourceUrl": "https://example.com" },
            { "id": "talk", "displayName": "Talk", "kind": "speech", "status": "verified", "prices": { "per_1k_characters": 0.3 }, "sourceUrl": "https://example.com" },
            { "id": "tokspeech", "displayName": "Token speech", "kind": "speech", "status": "verified", "prices": { "per_1m_input_tokens": 0.6, "per_1m_audio_output_tokens": 12 }, "sourceUrl": "https://example.com" },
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

        public IGenerationUsageStore Ledger { get; }

        public InMemoryEmbeddingUsageStore Unpriced { get; } = new();

        public InMemoryRunStore Runs { get; } = new();

        public InMemoryBudgetStore BudgetStore { get; } = new();

        public InMemoryChatStore Sessions { get; } = new();

        public BudgetService Budgets { get; }

        public DefaultGenerationUsageCapture Capture { get; }

        public Harness(BillingOptions? options = null, IGenerationUsageStore? ledger = null)
        {
            var pricing = new PricingService([], catalog: Catalog(), overrides: Overrides);
            Ledger = ledger ?? new InMemoryGenerationUsageStore();
            Budgets = new BudgetService(BudgetStore, Unpriced, generationUsageStore: Ledger, usageCacheTtl: TimeSpan.Zero);
            Capture = new DefaultGenerationUsageCapture(
                new DefaultGenerationUsageRecorder(new DefaultMediaCostService(pricing), Ledger),
                options,
                Runs,
                Budgets);
        }

        /// <summary>The priced rows of the generation store (a call without a price is an unpriced row: <see cref="UnpricedRowsAsync"/>).</summary>
        public async Task<IReadOnlyList<GenerationUsageRecord>> RowsAsync()
            => (await Ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken)).Where(row => !row.Unpriced).ToArray();

        public async Task<IReadOnlyList<GenerationUsageRecord>> UnpricedRowsAsync()
            => (await Ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken)).Where(row => row.Unpriced).ToArray();

        public async Task<EmbeddingPricingOverride> OverrideAsync(string model, string kind, string unit, decimal price)
        {
            var value = new EmbeddingPricingOverride(
                Guid.NewGuid(), "acme", model, 0m, "USD", DateTimeOffset.UtcNow, "admin", kind, "contract",
                new Dictionary<string, decimal> { [unit] = price });
            await Overrides.UpsertAsync(value, TestContext.Current.CancellationToken);
            return value;
        }

        public IImageGenerationClient Image(IImageGenerationClient inner) => GenerationCostRecording.Wrap(inner, Capture, Tenant);

        public ISpeechSynthesisClient Speech(ISpeechSynthesisClient inner) => GenerationCostRecording.Wrap(inner, Capture, Tenant);

        public ITranscriptionClient Transcription(ITranscriptionClient inner) => GenerationCostRecording.Wrap(inner, Capture, Tenant);

        public IVideoGenerationClient Video(IVideoGenerationClient inner) => GenerationCostRecording.Wrap(inner, Capture, Tenant);

        public ITalkingAvatarGenerationClient Avatar(ITalkingAvatarGenerationClient inner) => GenerationCostRecording.Wrap(inner, Capture, Tenant);
    }

    private static ImageGenerationRequest ImageRequest(int count = 2) => new("a cat", [], Count: count);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASuccessfulImageCallWritesOnePricedRowWithTheCallersContext()
    {
        var harness = new Harness();
        var agent = new AgentId(Guid.NewGuid());
        var run = AgentRunId.Create();
        await harness.Runs.CreateAsync(
            new AgentRun(run, agent, AgentVersionId.Create(), AgentRunState.Running, "draw", Tenant, DateTimeOffset.UtcNow)
            { UserId = "user-1", SessionId = "session-1" },
            Ct);
        var client = harness.Image(new FakeImage("acme-media", "pic"));

        using (GenerationUsageScope.Begin(new GenerationUsageContext(Tenant, "user-1", "session-1", run.Value.ToString())))
        {
            await client.GenerateAsync(ImageRequest(2), Ct);
        }

        var row = Assert.Single(await harness.RowsAsync());
        Assert.Equal(("image:per_image", 2m, 0.04m, 0.08m), (row.LineItem.Operation, row.LineItem.Units, row.LineItem.UnitCost, row.LineItem.TotalCost));
        Assert.Equal(
            (Tenant, "user-1", "session-1", run.Value.ToString(), agent.Value.ToString(), "pic", "acme-media"),
            (row.TenantId, row.UserId, row.SessionId, row.RunId, row.AgentId, row.ModelId, row.LineItem.ProviderName));
    }

    [Theory]
    [InlineData("comfyui", "flux1-schnell.safetensors")]
    [InlineData("comfyui-media", "workflow-template")]
    [InlineData("musetalk", "musetalk-1.5")]
    [InlineData("voicestudio", "studio-voice")]
    public async Task ALocalCallWithoutATimeIsPricedZeroNotUnpriced(string provider, string model)
    {
        var costs = new DefaultMediaCostService(null);

        var result = await costs.CostAsync("image", provider, model, new MediaUsageMeasure(Images: 1), Ct);

        Assert.True(result.IsPriced);
        Assert.Equal(0m, result.Cost!.TotalCost);
    }

    [Fact]
    public async Task APricedGenerationAddsItsCostToTheCostMetricAndAnUnpricedOneDoesNot()
    {
        var harness = new Harness();
        var costs = new List<(double Value, Dictionary<string, string> Tags)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == "lari.generation.cost")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            var map = tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value?.ToString() ?? string.Empty);
            if (map.GetValueOrDefault("provider") == "acme-media")
            {
                lock (costs) costs.Add((value, map));
            }
        });
        listener.Start();

        using (GenerationUsageScope.Begin(new GenerationUsageContext(Tenant, "user-1", "session-1", null)))
        {
            await harness.Image(new FakeImage("acme-media", "pic")).GenerateAsync(ImageRequest(2), Ct);
            await harness.Image(new FakeImage("acme-media", "model-without-a-price")).GenerateAsync(ImageRequest(1), Ct);
        }

        var cost = Assert.Single(costs);
        Assert.Equal(0.08, cost.Value, 6);
        Assert.Equal("image", cost.Tags["kind"]);
        Assert.Equal("pic", cost.Tags["model"]);
        Assert.Equal("USD", cost.Tags["currency"]);
        Assert.DoesNotContain(cost.Tags.Keys, key => key is "tenant" or "user" or "run");
    }

    [Fact]
    public async Task AnOverrideReplacesTheCatalogPriceAndRevertingRestoresIt()
    {
        var harness = new Harness();
        var client = harness.Image(new FakeImage("acme-media", "pic"));

        await client.GenerateAsync(ImageRequest(2), Ct);
        var value = await harness.OverrideAsync("pic", "image", PricingUnits.PerImage, 0.09m);
        await client.GenerateAsync(ImageRequest(2), Ct);
        await harness.Overrides.DeleteAsync(value.Id, Ct);
        await client.GenerateAsync(ImageRequest(2), Ct);

        var rows = (await harness.RowsAsync()).OrderBy(row => row.Timestamp).ToArray();
        Assert.Equal([0.08m, 0.18m, 0.08m], rows.Select(row => row.LineItem.TotalCost));
    }

    [Fact]
    public async Task EveryKindIsCostedWithItsOwnUnits()
    {
        var harness = new Harness();
        await harness.Image(new FakeImage("acme-media", "pic")).GenerateAsync(ImageRequest(1), Ct);
        await harness.Speech(new FakeSpeech("talk")).SynthesizeAsync(new SpeechSynthesisRequest(new string('x', 2000)), Ct);
        await harness.Video(new FakeVideo()).GenerateAsync(new VideoGenerationRequest("a clip", [], 6), Ct);
        await harness.Avatar(new FakeAvatar()).GenerateAsync(new TalkingAvatarGenerationRequest(ImageUri: "https://example.com/a.png", ScriptText: "hi", VoiceProfileId: "v"), Ct);

        var rows = (await harness.RowsAsync()).ToDictionary(row => row.LineItem.Operation);
        Assert.Equal(0.04m, rows["image:per_image"].LineItem.TotalCost);
        Assert.Equal((2m, 0.6m), (rows["speech:per_1k_characters"].LineItem.Units, rows["speech:per_1k_characters"].LineItem.TotalCost));
        Assert.Equal((6m, 3m), (rows["video:per_second"].LineItem.Units, rows["video:per_second"].LineItem.TotalCost));
        Assert.Equal((10m, 1m), (rows["avatar:per_second"].LineItem.Units, rows["avatar:per_second"].LineItem.TotalCost));
    }

    [Fact]
    public async Task ATranscriptionIsRecordedUnderItsOwnKindAndBilledByTheAudioSeconds()
    {
        var harness = new Harness();

        await harness.Transcription(new FakeTranscription(duration: 90)).TranscribeAsync(new TranscriptionRequest([1], "audio/mpeg"), Ct);

        var row = Assert.Single(await harness.RowsAsync());
        Assert.Equal(("transcription:per_minute", 1.5m, 0.009m), (row.LineItem.Operation, row.LineItem.Units, row.LineItem.TotalCost));
        Assert.Equal("hear", row.ModelId);
    }

    [Fact]
    public async Task ATranscriptionWithoutADurationIsRecordedAsUnpricedAndAFailedOneRecordsNothing()
    {
        var harness = new Harness();

        await harness.Transcription(new FakeTranscription(duration: null)).TranscribeAsync(new TranscriptionRequest([1], "audio/mpeg"), Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Transcription(new FakeTranscription(fail: true)).TranscribeAsync(new TranscriptionRequest([1], "audio/mpeg"), Ct));

        Assert.Empty(await harness.RowsAsync());
        Assert.Single(await harness.UnpricedRowsAsync());
    }

    [Fact]
    public async Task ASpeechClientThatReportsNoUsageIsBilledByTheCharactersOfTheInput()
    {
        var harness = new Harness();
        await harness.OverrideAsync("tokspeech", "speech", PricingUnits.Per1KCharacters, 1m);

        await harness.Speech(new FakeSpeech("tokspeech")).SynthesizeAsync(new SpeechSynthesisRequest(new string('x', 500)), Ct);

        var row = Assert.Single(await harness.RowsAsync());
        Assert.Equal(("speech:per_1k_characters", 0.5m, 0.5m), (row.LineItem.Operation, row.LineItem.Units, row.LineItem.TotalCost));
    }

    [Fact]
    public async Task AFailedOrCancelledCallRecordsNothing()
    {
        var harness = new Harness();
        var failing = harness.Image(new FakeImage("acme-media", "pic") { Failure = new InvalidOperationException("provider down") });
        var cancelled = harness.Image(new FakeImage("acme-media", "pic") { Failure = new OperationCanceledException() });

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.GenerateAsync(ImageRequest(), Ct));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.GenerateAsync(ImageRequest(), Ct));

        Assert.Empty(await harness.RowsAsync());
        Assert.Empty(await harness.UnpricedRowsAsync());
    }

    [Fact]
    public async Task TheSameGenerationIsRecordedOnce()
    {
        var harness = new Harness();
        var client = harness.Image(new FakeImage("acme-media", "pic") { RequestId = "gen-1" });

        await client.GenerateAsync(ImageRequest(1), Ct);
        await client.GenerateAsync(ImageRequest(1), Ct);

        Assert.Single(await harness.RowsAsync());
    }

    [Fact]
    public async Task ACostFailureNeverFailsTheGeneration()
    {
        var harness = new Harness(ledger: new ThrowingLedger());
        var client = harness.Image(new FakeImage("acme-media", "pic"));

        var result = await client.GenerateAsync(ImageRequest(2), Ct);

        Assert.Equal(2, result.Images.Count);
    }

    [Fact]
    public async Task AScopeOfAnotherTenantIsNeverUsed()
    {
        var harness = new Harness();
        var client = harness.Image(new FakeImage("acme-media", "pic"));

        using (GenerationUsageScope.Begin(new GenerationUsageContext("another-tenant", "intruder", "other-session", Guid.NewGuid().ToString(), "other-agent")))
        {
            await client.GenerateAsync(ImageRequest(1), Ct);
        }

        var row = Assert.Single(await harness.RowsAsync());
        Assert.Equal((Tenant, (string?)null, (string?)null, (string?)null), (row.TenantId, row.UserId, row.SessionId, row.AgentId));
    }

    [Fact]
    public async Task ACallWithoutAPriceIsRecordedAsUnpricedAndNotAsFree()
    {
        var harness = new Harness();

        await harness.Image(new FakeImage("acme-media", "mystery")).GenerateAsync(ImageRequest(1), Ct);

        Assert.Empty(await harness.RowsAsync());
        var row = Assert.Single(await harness.UnpricedRowsAsync());
        Assert.Equal(
            (true, (decimal?)null, "acme-media", "mystery", "image"),
            (row.Unpriced, row.Cost, row.LineItem.ProviderName, row.ModelId, row.LineItem.Operation));
        Assert.Equal(0m, row.LineItem.TotalCost); // so a sum over the cost counts nothing
        Assert.False(string.IsNullOrWhiteSpace(row.UnpricedReason));
        // The old ledger row of purpose GenerationUnpriced is no longer written: the call is counted once.
        Assert.Empty(await harness.Unpriced.ListAsync(Tenant, cancellationToken: Ct));
    }

    [Fact]
    public async Task AnUnpricedGenerationIsRecordedOnce()
    {
        var harness = new Harness();
        var client = harness.Image(new FakeImage("acme-media", "mystery") { RequestId = "gen-9" });

        await client.GenerateAsync(ImageRequest(1), Ct);
        await client.GenerateAsync(ImageRequest(1), Ct);

        Assert.Single(await harness.UnpricedRowsAsync());
    }

    [Fact]
    public async Task WithRecordingOffNothingIsRecorded()
    {
        var harness = new Harness(new BillingOptions(RecordGenerationUsage: false));

        await harness.Image(new FakeImage("acme-media", "pic")).GenerateAsync(ImageRequest(), Ct);

        Assert.Empty(await harness.RowsAsync());
    }

    [Fact]
    public async Task AnExhaustedCostBudgetStopsTheNextCallBeforeItIsSent()
    {
        var harness = new Harness();
        await harness.BudgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), Tenant, Limit: 0.05m, Period: BudgetPeriod.Monthly), Ct);
        var inner = new FakeImage("acme-media", "pic");
        var client = harness.Image(inner);

        await client.GenerateAsync(ImageRequest(2), Ct);
        var refused = await Assert.ThrowsAsync<LariException>(() => client.GenerateAsync(ImageRequest(1), Ct));

        Assert.Equal(LariErrorCategory.BudgetExceeded, refused.Category);
        Assert.Equal(1, inner.Calls);
        Assert.Single(await harness.RowsAsync());
    }

    [Fact]
    public async Task ABudgetCheckThatFailsLetsTheCallThrough()
    {
        var harness = new Harness();
        var failing = new Mock<IBudgetService>();
        failing.Setup(budgets => budgets.ValidateGenerationUsageAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("budget store down"));
        var capture = new DefaultGenerationUsageCapture(
            new DefaultGenerationUsageRecorder(new DefaultMediaCostService(null), harness.Ledger),
            budgets: failing.Object);
        var inner = new FakeImage("acme-media", "pic");

        await GenerationCostRecording.Wrap(inner, capture, Tenant).GenerateAsync(ImageRequest(1), Ct);

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task ImageEditsAreRecordedWithTheEditedImageAsInput()
    {
        var harness = new Harness();
        var client = harness.Image(new FakeImage("acme-media", "pic"));

        var result = await Assert.IsAssignableFrom<IImageEditingClient>(client)
            .EditAsync(new ImageEditRequest("brighter", [1, 2], "image/png", Count: 1), Ct);

        Assert.Single(result.Images);
        Assert.Equal(0.04m, Assert.Single(await harness.RowsAsync()).LineItem.TotalCost);
    }

    [Fact]
    public async Task AnEditBilledOnProcessedMegapixelsReadsTheSizeOfTheEditedImage()
    {
        var harness = new Harness();
        await ProcessedMegapixelPriceAsync(harness);
        var client = harness.Image(new FakeImage("acme", "pic") { Output = Png(1000, 1000) });

        await Assert.IsAssignableFrom<IImageEditingClient>(client)
            .EditAsync(new ImageEditRequest("brighter", Png(2000, 1000), "image/png", Count: 1), Ct);

        var rows = await harness.RowsAsync();
        Assert.Equal(
            [("image:per_input_megapixel", 2m), ("image:per_megapixel", 1m)],
            rows.Select(row => (row.LineItem.Operation, row.LineItem.Units)).OrderBy(line => line.Operation, StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReferenceImagesWithBytesCountAsInputMegapixels()
    {
        var harness = new Harness();
        await ProcessedMegapixelPriceAsync(harness);
        var client = harness.Image(new FakeImage("acme", "pic") { Output = Png(1000, 1000) });

        await client.GenerateAsync(new ImageGenerationRequest("x",
            [new ReferenceAsset("a", "image/png", Content: Png(1000, 500)), new ReferenceAsset("b", "image/png", Content: Png(500, 1000))]), Ct);

        var input = Assert.Single(await harness.RowsAsync(), row => row.LineItem.Operation == "image:per_input_megapixel");
        Assert.Equal(1m, input.LineItem.Units);
    }

    private static Task ProcessedMegapixelPriceAsync(Harness harness) => harness.Overrides.UpsertAsync(
        new EmbeddingPricingOverride(
            Guid.NewGuid(), "acme", "pic", 0m, "USD", DateTimeOffset.UtcNow, "admin", "image", "contract",
            new Dictionary<string, decimal> { [PricingUnits.PerMegapixel] = 0.01m, [PricingUnits.PerInputMegapixel] = 0.01m }),
        Ct);

    /// <summary>The signature and header chunk of a PNG: all the size reader needs.</summary>
    private static byte[] Png(int width, int height)
    {
        var data = new byte[24];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(data, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(20), height);
        return data;
    }

    [Fact]
    public async Task AJobIsRecordedWhenItsResultIsFetchedAndOnlyOnce()
    {
        var harness = new Harness();
        var inner = new FakeVideo();
        var client = Assert.IsAssignableFrom<IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>>(harness.Video(inner));

        var handle = await client.SubmitAsync(new VideoGenerationRequest("a clip", [], 4), cancellationToken: Ct);
        Assert.Empty(await harness.RowsAsync());
        await client.GetStatusAsync(handle, Ct);
        Assert.Empty(await harness.RowsAsync());
        await client.GetResultAsync(handle, Ct);
        await client.GetResultAsync(handle, Ct);

        var row = Assert.Single(await harness.RowsAsync());
        Assert.Equal(("video:per_second", 4m, 2m), (row.LineItem.Operation, row.LineItem.Units, row.LineItem.TotalCost));
    }

    [Fact]
    public async Task AGenerationInsideAToolCallIsReportedToTheCallWithItsCost()
    {
        var harness = new Harness();

        using var toolCall = ToolModelSpend.Begin();
        await harness.Image(new FakeImage("acme-media", "pic")).GenerateAsync(
            ImageRequest(1), Ct);

        var reported = Assert.Single(toolCall.Spend.Generations);
        Assert.Equal(("image", "pic", 0.04m, "USD"), (reported.Kind, reported.ModelId, reported.Cost, reported.Currency));
        Assert.Equal(0m, toolCall.Spend.TotalCostUsd);
    }

    [Fact]
    public async Task AWrapperKeepsExactlyTheCapabilitiesOfItsInnerClient()
    {
        var harness = new Harness();

        AssertSameCapabilities(new FakeImage("acme-media", "pic"), harness.Image(new FakeImage("acme-media", "pic")));
        AssertSameCapabilities(new FakeImageWithJobs(), harness.Image(new FakeImageWithJobs()));
        AssertSameCapabilities(new FakeSpeech("talk"), harness.Speech(new FakeSpeech("talk")));
        AssertSameCapabilities(new FakeVideo(), harness.Video(new FakeVideo()));
        AssertSameCapabilities(new FakeVideoPlain(), harness.Video(new FakeVideoPlain()));
        AssertSameCapabilities(new FakeVideoJobsOnly(), harness.Video(new FakeVideoJobsOnly()));
        AssertSameCapabilities(new FakeAvatar(), harness.Avatar(new FakeAvatar()));
        AssertSameCapabilities(new FakeAvatarPlain(), harness.Avatar(new FakeAvatarPlain()));
        AssertSameCapabilities(new FakeImageDeletable(), harness.Image(new FakeImageDeletable()));
        AssertSameCapabilities(new FakeVideoDeletable(), harness.Video(new FakeVideoDeletable()));
        AssertSameCapabilities(new FakeAvatarDeletable(), harness.Avatar(new FakeAvatarDeletable()));
        Assert.Same(harness.Image(new FakeImage("a", "b")).GetType(), harness.Image(new FakeImage("a", "b")).GetType());
        var once = harness.Image(new FakeImage("a", "b"));
        Assert.Same(once, harness.Image(once));
    }

    [Fact]
    public void AWrapperKeepsTheCapabilitiesOfEveryCombinationOfTheInnerClient()
    {
        var harness = new Harness();

        // Every combination of the optional capabilities of a video client (32), of an image client (8) and of an avatar client (8):
        // a combination the wrapper table forgets would lose a capability without any error.
        for (var flags = 0; flags < 32; flags++)
        {
            var video = new Moq.Mock<IVideoGenerationClient>();
            if ((flags & 1) != 0) video.As<IImageToVideoGenerationClient>();
            if ((flags & 2) != 0) video.As<IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>>();
            if ((flags & 4) != 0) video.As<IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>>();
            if ((flags & 8) != 0) video.As<ICancelableGenerationClient>();
            if ((flags & 16) != 0) video.As<IDeletableGenerationClient>();
            AssertSameCapabilities(video.Object, harness.Video(video.Object));
        }

        for (var flags = 0; flags < 16; flags++)
        {
            var image = new Moq.Mock<IImageGenerationClient>();
            if ((flags & 1) != 0) image.As<IImageEditingClient>();
            if ((flags & 2) != 0) image.As<IAsyncGenerationClient<ImageGenerationRequest, ImageGenerationResult>>();
            if ((flags & 4) != 0) image.As<IDeletableGenerationClient>();
            if ((flags & 8) != 0) image.As<IGenerationQueueStatus>();
            AssertSameCapabilities(image.Object, harness.Image(image.Object));

            var avatar = new Moq.Mock<ITalkingAvatarGenerationClient>();
            if ((flags & 1) != 0) avatar.As<IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>>();
            if ((flags & 2) != 0) avatar.As<ICancelableGenerationClient>();
            if ((flags & 4) != 0) avatar.As<IDeletableGenerationClient>();
            AssertSameCapabilities(avatar.Object, harness.Avatar(avatar.Object));
        }
    }

    [Theory]
    [InlineData("RecImageBase", 16)]
    [InlineData("RecVideoBase", 32)]
    [InlineData("RecAvatarBase", 8)]
    public void ThereIsOneWrapperClassForEveryCombinationOfTheCapabilitiesOfAKind(string baseName, int combinations)
    {
        // 2 to the number of optional capabilities the test above covers: a capability added there needs its classes too.
        var wrappers = typeof(GenerationCostRecording)
            .GetNestedTypes(System.Reflection.BindingFlags.NonPublic)
            .Where(type => !type.IsAbstract && type.BaseType?.Name == baseName)
            .ToArray();

        Assert.Equal(combinations, wrappers.Length);
    }

    [Fact]
    public async Task AWrapperForwardsADeletionToItsInnerClientAndRecordsNothing()
    {
        var harness = new Harness();
        var handle = new GenerationJobHandle("job", "acme-media", "avi");

        var outcome = await Assert.IsAssignableFrom<IDeletableGenerationClient>(harness.Avatar(new FakeAvatarDeletable()))
            .DeleteAsync(handle, Ct);

        Assert.Equal(GenerationJobDeletion.JobActive, outcome);
        Assert.Empty(await harness.RowsAsync());
    }

    [Fact]
    public async Task TheToolInvokerOpensTheScopeOfTheCallAroundTheTool()
    {
        GenerationUsageContext? seen = null;
        var inner = new CapturingInvoker(() => seen = GenerationUsageScope.Current);
        var runId = AgentRunId.Create();

        await new GenerationScopedToolInvoker(inner).InvokeAsync(
            new ToolInvocationContext("call-1", "draw", "{}", runId, Tenant) { UserId = "user-1", SessionId = "session-1" },
            Ct);

        Assert.Equal(new GenerationUsageContext(Tenant, "user-1", "session-1", runId.Value.ToString()), seen);
        Assert.Null(GenerationUsageScope.Current);
    }

    [Fact]
    public async Task TheTenantAwareProviderHandsOutRecordingClientsOnlyWhenACaptureIsGiven()
    {
        const string module = "acme-media";
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(Tenant, module, true, DateTimeOffset.UtcNow, "test"), cancellationToken: Ct);
        var config = new InMemoryModuleConfigStore();
        await config.UpsertAsync(new ModuleConfigValue(Tenant, module, "ApiKey", "k", IsSecret: false, DateTimeOffset.UtcNow, "admin"), cancellationToken: Ct);
        var harness = new Harness();
        var factory = new ImageFactory(module);

        var recording = new TenantAwareImageGenerationClientProvider(enablement, [factory], config, usageCapture: harness.Capture);
        var plain = new TenantAwareImageGenerationClientProvider(enablement, [factory], config);

        var wrapped = await recording.GetClientAsync(module, Tenant, Ct);
        var raw = await plain.GetClientAsync(module, Tenant, Ct);
        await wrapped!.GenerateAsync(ImageRequest(1), Ct);

        Assert.True(GenerationCostRecording.IsRecording(wrapped));
        Assert.IsType<FakeImage>(raw);
        Assert.Single(await harness.RowsAsync());
    }

    [Fact]
    public async Task AnalyticsIncludeGenerationCostAndCountUnpricedCallsWithoutAddingTokens()
    {
        var harness = new Harness();
        var agent = new AgentId(Guid.NewGuid());
        var run = AgentRunId.Create();
        await harness.Runs.CreateAsync(
            new AgentRun(run, agent, AgentVersionId.Create(), AgentRunState.Running, "draw", Tenant, DateTimeOffset.UtcNow) { UserId = "user-1" },
            Ct);
        using (GenerationUsageScope.Begin(new GenerationUsageContext(Tenant, "user-1", null, run.Value.ToString())))
        {
            await harness.Image(new FakeImage("acme-media", "pic")).GenerateAsync(ImageRequest(2), Ct);
            await harness.Image(new FakeImage("acme-media", "mystery")).GenerateAsync(ImageRequest(1), Ct);
        }

        var service = new UsageAnalyticsService(harness.Sessions, harness.Unpriced, generationUsageStore: harness.Ledger);
        var report = await service.GetReportAsync(Tenant, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), Ct);

        Assert.Equal((0.08m, 0L), (report.TotalCost, report.TotalTokens));
        Assert.Equal(0.08m, report.ByAgent.Single(item => item.AgentId == agent.Value.ToString()).TotalCost);
        Assert.Equal(0.08m, report.ByUser.Single(item => item.UserId == "user-1").TotalCost);
        Assert.Equal(0.08m, Assert.Single(report.DailyBuckets).TotalCost);
        var priced = Assert.Single(report.ByGeneration, item => item.ModelId == "pic");
        Assert.Equal(("image", "per_image", "acme-media", 2m, 0.08m, 0), (priced.Kind, priced.Unit, priced.Provider, priced.Units, priced.Cost, priced.UnpricedRecords));
        var unpriced = Assert.Single(report.ByGeneration, item => item.ModelId == "mystery");
        Assert.Equal(("image", (string?)null, 0m, 1), (unpriced.Kind, unpriced.Unit, unpriced.Cost, unpriced.UnpricedRecords));
        Assert.Empty(report.EmbeddingByPurpose);
    }

    private static void AssertSameCapabilities(object inner, object wrapped)
    {
        static string[] Capabilities(object value) => value.GetType().GetInterfaces()
            .Where(type => type.Namespace == typeof(IImageGenerationClient).Namespace)
            .Select(type => type.ToString())
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(Capabilities(inner), Capabilities(wrapped));
    }

    private sealed class FakeImageDeletable() : FakeImage("acme-media", "pic"), IDeletableGenerationClient
    {
        public Task<GenerationJobDeletion> DeleteAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(GenerationJobDeletion.Deleted);
    }

    private sealed class FakeVideoDeletable : FakeVideoPlain, IDeletableGenerationClient
    {
        public Task<GenerationJobDeletion> DeleteAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(GenerationJobDeletion.Deleted);
    }

    private sealed class FakeAvatarDeletable : FakeAvatarPlain, IDeletableGenerationClient
    {
        public Task<GenerationJobDeletion> DeleteAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(GenerationJobDeletion.JobActive);
    }

    private class FakeImage(string provider, string model) : IImageGenerationClient, IImageEditingClient
    {
        public Exception? Failure { get; init; }

        public string? RequestId { get; init; }

        public byte[] Output { get; init; } = [1];

        public int Calls { get; private set; }

        public Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
            => Result(request.Count);

        public Task<ImageGenerationResult> EditAsync(ImageEditRequest request, CancellationToken cancellationToken = default)
            => Result(request.Count);

        private Task<ImageGenerationResult> Result(int count)
        {
            Calls++;
            if (Failure is not null) throw Failure;
            return Task.FromResult(new ImageGenerationResult(
                Enumerable.Range(0, count).Select(_ => new GeneratedImage(Output, "image/png", ProviderRequestId: RequestId)).ToArray(),
                provider,
                model));
        }
    }

    private sealed class FakeImageWithJobs : IImageGenerationClient, IAsyncGenerationClient<ImageGenerationRequest, ImageGenerationResult>
    {
        public Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new ImageGenerationResult([new GeneratedImage([1], "image/png")], "acme-media", "pic"));

        public Task<GenerationJobHandle> SubmitAsync(ImageGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobHandle("job", "acme-media", "pic"));

        public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobStatus(GenerationJobState.Completed));

        public Task<ImageGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => GenerateAsync(new ImageGenerationRequest("x", []), cancellationToken);
    }

    private sealed class FakeTranscription(double? duration = null, bool fail = false) : ITranscriptionClient
    {
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default)
            => fail
                ? throw new InvalidOperationException("boom")
                : Task.FromResult(new TranscriptionResult("text", [], "acme-media", "hear", DurationSeconds: duration));
    }

    private sealed class FakeSpeech(string model) : ISpeechSynthesisClient
    {
        public Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new SpeechSynthesisResult("key", "audio/mpeg", "acme-media", model, [1]));
    }

    private class FakeVideoPlain : IVideoGenerationClient
    {
        public Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoGenerationResult(new GeneratedVideo([1], "video/mp4", request.DurationSeconds), "acme-media", "clip"));
    }

    private sealed class FakeVideoJobsOnly : FakeVideoPlain, IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>
    {
        public Task<GenerationJobHandle> SubmitAsync(VideoGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobHandle("job-1", "acme-media", "clip"));

        public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobStatus(GenerationJobState.Completed));

        public Task<VideoGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => GenerateAsync(new VideoGenerationRequest("x", [], 4), cancellationToken);
    }

    private sealed class FakeVideo : FakeVideoPlain,
        IImageToVideoGenerationClient,
        IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>,
        IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>,
        ICancelableGenerationClient
    {
        public Task<VideoGenerationResult> GenerateFromImageAsync(VideoImageGenerationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoGenerationResult(new GeneratedVideo([1], "video/mp4", request.DurationSeconds), "acme-media", "clip"));

        public Task<GenerationJobHandle> SubmitAsync(VideoGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobHandle("job-1", "acme-media", "clip"));

        public Task<GenerationJobHandle> SubmitAsync(VideoImageGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobHandle("job-2", "acme-media", "clip"));

        public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobStatus(GenerationJobState.Completed));

        Task<VideoGenerationResult> IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>.GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
            => GenerateAsync(new VideoGenerationRequest("x", [], 4), cancellationToken);

        Task<VideoGenerationResult> IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>.GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
            => GenerateAsync(new VideoGenerationRequest("x", [], 4), cancellationToken);

        public Task CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private class FakeAvatarPlain : ITalkingAvatarGenerationClient
    {
        public Task<TalkingAvatarGenerationResult> GenerateAsync(TalkingAvatarGenerationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new TalkingAvatarGenerationResult(new GeneratedTalkingAvatar([1], "video/mp4", 10), "acme-media", "avi"));
    }

    private sealed class FakeAvatar : FakeAvatarPlain, IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>, ICancelableGenerationClient
    {
        public Task<GenerationJobHandle> SubmitAsync(TalkingAvatarGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobHandle("job", "acme-media", "avi"));

        public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobStatus(GenerationJobState.Completed));

        public Task<TalkingAvatarGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => GenerateAsync(new TalkingAvatarGenerationRequest(), cancellationToken);

        public Task CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ImageFactory(string module) : IImageGenerationClientFactory
    {
        public string ModuleName => module;

        public IImageGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config) => new FakeImage("acme-media", "pic");
    }

    private sealed class CapturingInvoker(Action capture) : IToolInvoker
    {
        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            capture();
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ok"));
        }
    }

    private sealed class ThrowingLedger : IGenerationUsageStore
    {
        public ValueTask RecordAsync(GenerationUsageRecord record, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("ledger down");

        public ValueTask<IReadOnlyList<GenerationUsageRecord>> ListAsync(string tenantId, string? userId = null, string? providerName = null, DateTimeOffset? since = null, DateTimeOffset? until = null, int limit = 5000, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<GenerationUsageRecord>>([]);

        public ValueTask<IReadOnlyList<GenerationUsageTotal>> SumAsync(string tenantId, DateTimeOffset? since = null, DateTimeOffset? until = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<GenerationUsageTotal>>([]);
    }
}
