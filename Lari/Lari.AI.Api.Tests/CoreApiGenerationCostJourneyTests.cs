using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The reference host records the cost of generation automatically: a tool that resolves an image, speech or video client from
/// the tenant-aware providers runs inside an agent run, and the successful call lands in the usage ledger with the catalog price,
/// then with an administrator's override, then with the catalog price again once the override is deleted. The same rows feed
/// usage analytics and the cost budgets, and an exhausted budget stops the next call.
/// </summary>
public sealed class CoreApiGenerationCostJourneyTests
{
    private const string ImageModule = "fake-image-media";
    private const string SpeechModule = "fake-speech-media";
    private const string VideoModule = "fake-video-media";
    private const string GenerationModule = "generation-cost-test";

    // Models of the bundled catalog: runway-media / bria_fibo_1_5 is 0.05 per image, elevenlabs-media / eleven_flash_v2_5 is
    // 0.04 per 1,000 characters and runway / act_two is 0.05 per second.
    private const string ImageProvider = "runway-media";
    private const string ImageModel = "bria_fibo_1_5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ImageCostFollowsTheCatalogThenTheOverrideThenTheCatalogAgain()
    {
        await using var world = await World.CreateAsync();

        await world.RunToolAsync(World.ImageTool);
        var overrideId = await world.CreateOverrideAsync(ImageProvider, ImageModel, "image", new { per_image = 0.5m });
        await world.RunToolAsync(World.ImageTool);
        using (var delete = await world.Client.DeleteAsync($"/api/admin/pricing/overrides/{overrideId}", Ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        }

        await world.RunToolAsync(World.ImageTool);

        var rows = await world.RowsAsync();
        Assert.Equal([0.10m, 1.00m, 0.10m], rows.Select(row => row.LineItem.TotalCost));
        var first = rows[0];
        Assert.Equal(
            (world.TenantId, World.UserId, world.AgentId, ImageProvider, ImageModel, "image:per_image", 2m, 0.05m),
            (first.TenantId, first.UserId, first.AgentId, first.LineItem.ProviderName, first.ModelId, first.LineItem.Operation, first.LineItem.Units, first.LineItem.UnitCost));
        Assert.False(string.IsNullOrWhiteSpace(first.RunId));
        Assert.Equal(3, rows.Select(row => row.RunId).Distinct().Count());
    }

    [Fact]
    public async Task SpeechAndVideoAreRecordedWithTheirOwnUnits()
    {
        await using var world = await World.CreateAsync();

        await world.RunToolAsync(World.SpeechTool);
        await world.RunToolAsync(World.VideoTool);

        var rows = (await world.RowsAsync()).ToDictionary(row => row.LineItem.Operation);
        Assert.Equal((1m, 0.04m), (rows["speech:per_1k_characters"].LineItem.Units, rows["speech:per_1k_characters"].LineItem.TotalCost));
        Assert.Equal((10m, 0.5m), (rows["video:per_second"].LineItem.Units, rows["video:per_second"].LineItem.TotalCost));
    }

    [Fact]
    public async Task AnalyticsAndBudgetsIncludeGenerationAndAnExhaustedBudgetStopsTheNextCall()
    {
        await using var world = await World.CreateAsync();
        using (var create = await world.Client.PostAsJsonAsync(
            "/api/admin/budgets",
            new { userId = (string?)null, limitType = "Currency", limit = 0.15m, period = "Monthly", alertThreshold = 0.8m, isActive = true, currency = "USD" },
            Ct))
        {
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        }

        await world.RunToolAsync(World.ImageTool);
        await world.RunToolAsync(World.ImageTool);
        var refused = await Assert.ThrowsAsync<Lari.AI.Core.Shared.Errors.LariException>(() => world.RunToolAsync(World.ImageTool));

        // The third call was refused before it was sent, as a budget stop of the run: two rows, two provider calls.
        Assert.Equal(Lari.AI.Core.Shared.Errors.LariErrorCategory.BudgetExceeded, refused.Category);
        Assert.Equal(2, (await world.RowsAsync()).Count);
        Assert.Equal(2, world.ImageCalls);

        using var analytics = JsonDocument.Parse(await world.Client.GetStringAsync("/api/admin/analytics/usage", Ct));
        var report = analytics.RootElement;
        Assert.Equal(0.20m, report.GetProperty("totalCost").GetDecimal());
        Assert.Equal(0, report.GetProperty("totalTokens").GetInt64());
        var generation = Assert.Single(report.GetProperty("byGeneration").EnumerateArray());
        Assert.Equal(("image", "per_image", ImageProvider, ImageModel, 4m, 0.20m, 0), (
            generation.GetProperty("kind").GetString(),
            generation.GetProperty("unit").GetString(),
            generation.GetProperty("provider").GetString(),
            generation.GetProperty("modelId").GetString(),
            generation.GetProperty("units").GetDecimal(),
            generation.GetProperty("cost").GetDecimal(),
            generation.GetProperty("unpricedRecords").GetInt32()));
        Assert.Equal(0.20m, report.GetProperty("byAgent").EnumerateArray()
            .Single(item => item.GetProperty("agentId").GetString() == world.AgentId).GetProperty("totalCost").GetDecimal());

        using var reconciliation = JsonDocument.Parse(await world.Client.GetStringAsync("/api/admin/analytics/usage/reconciliation", Ct));
        var currency = Assert.Single(reconciliation.RootElement.GetProperty("currencies").EnumerateArray());
        Assert.Equal((0.20m, 0.20m), (currency.GetProperty("generation").GetDecimal(), currency.GetProperty("total").GetDecimal()));
        using var inverted = await world.Client.GetAsync("/api/admin/analytics/usage/reconciliation?from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, inverted.StatusCode);

        using var progress = JsonDocument.Parse(await world.Client.GetStringAsync("/api/admin/budgets/progress", Ct));
        var budget = Assert.Single(progress.RootElement.GetProperty("budgets").EnumerateArray());
        Assert.Equal(0.20m, budget.GetProperty("currentSpend").GetDecimal());
        Assert.True(budget.GetProperty("isBreached").GetBoolean());
    }

    [Fact]
    public async Task ACallWithoutAPriceIsShownAsUnpricedInAnalytics()
    {
        await using var world = await World.CreateAsync(imageModel: "model-nobody-priced");

        await world.RunToolAsync(World.ImageTool);

        // The call is one unpriced row of the generation store: unknown cost, no zero.
        var row = Assert.Single(await world.RowsAsync());
        Assert.True(row.Unpriced);
        Assert.Null(row.Cost);
        using var analytics = JsonDocument.Parse(await world.Client.GetStringAsync("/api/admin/analytics/usage", Ct));
        var generation = Assert.Single(analytics.RootElement.GetProperty("byGeneration").EnumerateArray());
        Assert.Equal(("image", "model-nobody-priced", 0m, 1), (
            generation.GetProperty("kind").GetString(),
            generation.GetProperty("modelId").GetString(),
            generation.GetProperty("cost").GetDecimal(),
            generation.GetProperty("unpricedRecords").GetInt32()));
        Assert.Equal(0m, analytics.RootElement.GetProperty("totalCost").GetDecimal());
    }

    [Fact]
    public async Task RecordingCanBeTurnedOffInConfiguration()
    {
        await using var world = await World.CreateAsync(settings: new Dictionary<string, string?> { ["Lari:Billing:RecordGenerationUsage"] = "false" });

        await world.RunToolAsync(World.ImageTool);

        Assert.Equal(1, world.ImageCalls);
        Assert.Empty(await world.RowsAsync());
    }

    private sealed class World : IAsyncDisposable
    {
        public const string UserId = "journey-user";
        public const string ImageTool = "generate_test_image";
        public const string SpeechTool = "generate_test_speech";
        public const string VideoTool = "generate_test_video";

        private readonly CoreApiFactory _factory;
        private readonly CoreApiTestTenant _tenant;
        private readonly GenerationTools _tools;

        private World(CoreApiFactory factory, CoreApiTestTenant tenant, GenerationTools tools, string agentId)
        {
            _factory = factory;
            _tenant = tenant;
            _tools = tools;
            AgentId = agentId;
        }

        public HttpClient Client => _tenant.Client;

        public string TenantId => _tenant.TenantId;

        public string AgentId { get; }

        public int ImageCalls => _tools.ImageCalls;

        public static async Task<World> CreateAsync(string imageModel = ImageModel, IReadOnlyDictionary<string, string?>? settings = null)
        {
            var tools = new GenerationTools();
            var factory = new CoreApiFactory
            {
                Settings = settings ?? new Dictionary<string, string?>(),
                TestServiceConfiguration = services =>
                {
                    services.AddSingleton<IImageGenerationClientFactory>(new FakeImageFactory(tools, imageModel));
                    services.AddSingleton<ISpeechSynthesisClientFactory>(new FakeSpeechFactory());
                    services.AddSingleton<IVideoGenerationClientFactory>(new FakeVideoFactory());
                }
            };
            var tenant = await CoreApiTestTenant.CreateAsync(factory);
            try
            {
                var enablement = factory.Services.GetRequiredService<IModuleEnablementStore>();
                var config = factory.Services.GetRequiredService<IModuleConfigStore>();
                foreach (var module in new[] { ImageModule, SpeechModule, VideoModule, GenerationModule })
                {
                    await enablement.UpsertAsync(new ModuleEnablementRecord(tenant.TenantId, module, true, DateTimeOffset.UtcNow, "test"), cancellationToken: Ct);
                }

                foreach (var module in new[] { ImageModule, SpeechModule, VideoModule, "openrouter" })
                {
                    await config.UpsertAsync(new ModuleConfigValue(tenant.TenantId, module, "ApiKey", "k", IsSecret: false, DateTimeOffset.UtcNow, "test"), cancellationToken: Ct);
                }

                tools.Bind(
                    factory.Services.GetRequiredService<IImageGenerationClientProvider>(),
                    factory.Services.GetRequiredService<ISpeechSynthesisClientProvider>(),
                    factory.Services.GetRequiredService<IVideoGenerationClientProvider>());
                await factory.Services.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(typeof(GenerationTools), tools, GenerationModule, Ct);

                using var enableChat = await tenant.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, Ct);
                Assert.Equal(HttpStatusCode.OK, enableChat.StatusCode);
                using var create = await tenant.Client.PostAsJsonAsync(
                    "/api/admin/agents",
                    new
                    {
                        name = "artist",
                        description = "Generation cost test agent",
                        systemPrompt = "You draw.",
                        chatClientName = "openrouter",
                        modelId = "openai/gpt-4o-mini",
                        temperature = 0.5,
                        topP = 1.0,
                        topK = 40,
                        maxOutputTokens = 512,
                        isEnabled = true,
                        toolNames = new[] { ImageTool, SpeechTool, VideoTool },
                        knowledgeBases = Array.Empty<string>(),
                        tags = new[] { "generation-cost-test" }
                    },
                    Ct);
                Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(Ct));
                using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(Ct));
                return new World(factory, tenant, tools, created.RootElement.GetProperty("id").GetGuid().ToString());
            }
            catch
            {
                await tenant.DisposeAsync();
                await factory.DisposeAsync();
                throw;
            }
        }

        /// <summary>Runs one deterministic plan of one tool through the real runtime, pipeline and invoker.</summary>
        public async Task<List<AgentRunEvent>> RunToolAsync(string tool)
        {
            var events = new List<AgentRunEvent>();
            var request = new AgentRunRequest(new AgentId(Guid.Parse(AgentId)), $"tool-seq:{tool}")
            {
                TenantId = TenantId,
                UserId = UserId,
                ExecutionMode = AgentRunExecutionMode.Deterministic
            };
            await foreach (var item in _factory.Services.GetRequiredService<IAgentRuntime>().RunAsync(request, Ct))
            {
                events.Add(item);
            }

            Assert.Contains(events, item => item.Type == AgentRunEventType.RunCompleted);
            return events;
        }

        public async Task<IReadOnlyList<GenerationUsageRecord>> RowsAsync()
            => (await _factory.Services.GetRequiredService<IGenerationUsageStore>().ListAsync(TenantId, cancellationToken: Ct))
                .OrderBy(row => row.Timestamp)
                .ToArray();

        public async Task<Guid> CreateOverrideAsync(string provider, string model, string kind, object prices)
        {
            using var response = await Client.PostAsJsonAsync(
                "/api/admin/pricing/overrides",
                new { provider, modelName = model, kind, note = "Negotiated contract", prices },
                Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return body.RootElement.GetProperty("id").GetGuid();
        }

        public async ValueTask DisposeAsync()
        {
            await _tenant.DisposeAsync();
            await _factory.DisposeAsync();
        }
    }

    /// <summary>The tool a host author writes: it resolves a client from the tenant-aware provider and calls it.</summary>
    private sealed class GenerationTools
    {
        private IImageGenerationClientProvider? _images;
        private ISpeechSynthesisClientProvider? _speech;
        private IVideoGenerationClientProvider? _video;
        private int _imageCalls;

        public int ImageCalls => Volatile.Read(ref _imageCalls);

        public void CountImageCall() => Interlocked.Increment(ref _imageCalls);

        public void Bind(IImageGenerationClientProvider images, ISpeechSynthesisClientProvider speech, IVideoGenerationClientProvider video)
            => (_images, _speech, _video) = (images, speech, video);

        [LariTool(World.ImageTool)]
        public async Task<string> Image(ToolInvocationContext context, CancellationToken cancellationToken)
        {
            var client = await _images!.GetClientAsync(ImageModule, context.TenantId, cancellationToken)
                ?? throw new InvalidOperationException("no image client");
            var result = await client.GenerateAsync(new ImageGenerationRequest("a cat", [], Count: 2), cancellationToken);
            return $"{result.Images.Count} images";
        }

        [LariTool(World.SpeechTool)]
        public async Task<string> Speech(ToolInvocationContext context, CancellationToken cancellationToken)
        {
            var client = await _speech!.GetClientAsync(SpeechModule, context.TenantId, cancellationToken)
                ?? throw new InvalidOperationException("no speech client");
            var result = await client.SynthesizeAsync(new SpeechSynthesisRequest(new string('x', 1000)), cancellationToken);
            return result.ContentType;
        }

        [LariTool(World.VideoTool)]
        public async Task<string> Video(ToolInvocationContext context, CancellationToken cancellationToken)
        {
            var client = await _video!.GetClientAsync(VideoModule, context.TenantId, cancellationToken)
                ?? throw new InvalidOperationException("no video client");
            var result = await client.GenerateAsync(new VideoGenerationRequest("a clip", [], 10), cancellationToken);
            return result.Video.ContentType;
        }
    }

    private sealed class FakeImageFactory(GenerationTools tools, string model) : IImageGenerationClientFactory
    {
        public string ModuleName => ImageModule;

        public IImageGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
            => new FakeImageClient(tools, model);
    }

    private sealed class FakeImageClient(GenerationTools tools, string model) : IImageGenerationClient
    {
        public Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
        {
            tools.CountImageCall();
            return Task.FromResult(new ImageGenerationResult(
                Enumerable.Range(0, request.Count).Select(_ => new GeneratedImage([1], "image/png")).ToArray(),
                ImageProvider,
                model));
        }
    }

    private sealed class FakeSpeechFactory : ISpeechSynthesisClientFactory
    {
        public string ModuleName => SpeechModule;

        public ISpeechSynthesisClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config) => new FakeSpeechClient();
    }

    private sealed class FakeSpeechClient : ISpeechSynthesisClient
    {
        public Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new SpeechSynthesisResult("key", "audio/mpeg", "elevenlabs-media", "eleven_flash_v2_5", [1]));
    }

    private sealed class FakeVideoFactory : IVideoGenerationClientFactory
    {
        public string ModuleName => VideoModule;

        public IVideoGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config) => new FakeVideoClient();
    }

    private sealed class FakeVideoClient : IVideoGenerationClient
    {
        public Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoGenerationResult(new GeneratedVideo([1], "video/mp4", request.DurationSeconds), "runway", "act_two"));
    }
}
