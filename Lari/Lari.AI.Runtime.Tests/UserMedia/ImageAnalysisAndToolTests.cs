using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.UserMedia.Application;
using Microsoft.Extensions.AI;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.UserMedia;

public sealed class ImageAnalysisAndToolTests
{
    private const string Tenant = "tenant-1";
    private const string User = "user-1";
    private static readonly byte[] Png = [137, 80, 78, 71];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheTenantVisionClientAndModelWinOverTheRun()
    {
        var run = new Vision("run-client", "run-model", supportsImages: true);
        var tenant = new Vision("vision-client", "vision-model", supportsImages: true);
        var service = await ServiceAsync(new Clients(run, tenant), new TenantImageInputSettings
        {
            Mode = ImageInputMode.DescribeOnAttach, VisionClientName = "vision-client", VisionModelId = "vision-model"
        });

        var result = await service.AnalyzeAsync(Tenant, Png, "image/png", "what is it?", "run-client", "run-model", Ct);

        Assert.True(result.IsOk, result.Status + " " + result.ModelId + " " + result.Provider);
        Assert.Equal("vision-model", result.ModelId);
        Assert.Equal(1, tenant.Calls);
        Assert.Equal(0, run.Calls);
    }

    [Fact]
    public async Task TheRunClientAndModelAreUsedWhenTheTenantNamesNone()
    {
        var run = new Vision("run-client", "run-model", supportsImages: true);
        var service = await ServiceAsync(new Clients(run), new TenantImageInputSettings());

        var result = await service.AnalyzeAsync(Tenant, Png, "image/png", null, "run-client", "run-model", Ct);

        Assert.True(result.IsOk, result.Status + " " + result.ModelId + " " + result.Provider);
        Assert.Equal("run-model", result.ModelId);
    }

    [Fact]
    public async Task TheVisionCallIsRecordedAsImageAnalysisUsageAndReturnedToTheCaller()
    {
        var run = new Vision("run-client", "run-model", supportsImages: true);
        var recorder = new Recorder();
        var settings = new InMemorySystemSettingsStore();
        await settings.UpsertAsync(LariSystemSettings.CreateDefault(Tenant), Ct);
        var service = new ImageAnalysisService(new Clients(run), settings, usageRecorder: recorder);

        var result = await service.AnalyzeAsync(Tenant, Png, "image/png", null, "run-client", "run-model", Ct);

        Assert.True(result.IsOk);
        Assert.Equal(new Lari.AI.Core.Billing.Domain.TokenUsage(200, 20), result.Usage);
        Assert.NotNull(result.DurationMs);
        var call = Assert.Single(recorder.Calls);
        Assert.Equal(Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose.ImageAnalysis, call.Purpose);
        Assert.Equal("run-model", call.Model);
        Assert.Equal(200, call.Usage?.InputTokenCount);
    }

    [Fact]
    public async Task EachProviderCallIsReportedOnceToTheToolCallInProgress_WithItsPrice()
    {
        var run = new Vision("run-client", "run-model", supportsImages: true);
        var settings = new InMemorySystemSettingsStore();
        await settings.UpsertAsync(LariSystemSettings.CreateDefault(Tenant), Ct);
        var service = new ImageAnalysisService(
            new Clients(run), settings, new FixedPrice(new ModelPricing("run-model", 5_000m, 0m)), new Lari.AI.Runtime.Billing.Application.DefaultCostCalculator());

        using var toolCall = Lari.AI.Core.Billing.Domain.ToolModelSpend.Begin();
        var result = await service.AnalyzeAsync(Tenant, Png, "image/png", null, "run-client", "run-model", Ct);

        Assert.True(result.IsOk);
        var reported = Assert.Single(toolCall.Spend.Calls);
        Assert.Equal("vision", reported.Purpose);
        Assert.Equal("run-model", reported.ModelId);
        Assert.Equal(1.0m, reported.CostUsd);
        Assert.Equal(result.EstimatedCostUsd, toolCall.Spend.TotalCostUsd);
    }

    [Fact]
    public async Task TheCacheWriteTokensThatCarryTheImage_AreCountedInTheUsageAndTheCost()
    {
        // Anthropic reports an image as cache-write tokens: the plain input count is only the text around it.
        var usage = new UsageDetails
        {
            InputTokenCount = 4,
            OutputTokenCount = 20,
            AdditionalCounts = new AdditionalPropertiesDictionary<long>
            {
                ["cache_write_input_tokens"] = 3465,
                ["cache_write_1h_input_tokens"] = 1000
            }
        };
        var run = new Vision("run-client", "run-model", supportsImages: true, usage);
        var settings = new InMemorySystemSettingsStore();
        await settings.UpsertAsync(LariSystemSettings.CreateDefault(Tenant), Ct);
        var pricing = new ModelPricing("run-model", 1_000_000m, 0m, null, 2_000_000m, PricePer1MCacheWrite1h: 4_000_000m);
        var service = new ImageAnalysisService(new Clients(run), settings, new FixedPrice(pricing), new Lari.AI.Runtime.Billing.Application.DefaultCostCalculator());

        using var toolCall = Lari.AI.Core.Billing.Domain.ToolModelSpend.Begin();
        var result = await service.AnalyzeAsync(Tenant, Png, "image/png", null, "run-client", "run-model", Ct);

        Assert.True(result.IsOk);
        var reported = Assert.Single(toolCall.Spend.Calls);
        Assert.Equal(3465, reported.Usage?.CacheWriteTokens);
        Assert.Equal(1000, reported.Usage?.CacheWrite1hTokens);
        Assert.Equal(3465, result.Usage?.CacheWriteTokens);
        // 4 input at 1, 2,465 five-minute writes at 2 and 1,000 one-hour writes at 4 (per token, in millionths).
        Assert.Equal(4m + 2465m * 2m + 1000m * 4m, reported.CostUsd);
        Assert.Equal(result.EstimatedCostUsd, toolCall.Spend.TotalCostUsd);
    }

    [Theory]
    [InlineData("A: referencia", "A: referencia")]
    [InlineData("Foto (frente) 2/3", "Foto (frente) 2/3")]
    [InlineData("a\"b<script>\nc", "a b script c")]
    public void ALabelKeepsItsPunctuation_ButNotMarkupOrQuotesOrLineBreaks(string label, string expected)
        => Assert.Equal(expected, ImageAnalysisService.CleanLabel(label));

    [Fact]
    public async Task ACallOutsideAToolCallReportsNothing()
    {
        var run = new Vision("run-client", "run-model", supportsImages: true);
        var service = await ServiceAsync(new Clients(run), new TenantImageInputSettings());

        var result = await service.AnalyzeAsync(Tenant, Png, "image/png", null, "run-client", "run-model", Ct);

        Assert.True(result.IsOk);
        Assert.Null(Lari.AI.Core.Billing.Domain.ToolModelSpend.Current);
    }

    private sealed class FixedPrice(ModelPricing pricing) : Lari.AI.Core.Billing.Ports.IPricingService
    {
        public Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelPricing?>(pricing);
    }

    [Fact]
    public async Task TheToolBillsTheVisionCallToTheUserAndAgentOfTheRun()
    {
        var tools = await ToolsAsync(attached: "img-1");

        await tools.Tools.AnalyzeImageAsync(tools.Context, "img-1", null, Ct);

        var scope = Assert.Single(tools.Analysis.Scopes);
        Assert.Equal(Tenant, scope!.TenantId);
        Assert.Equal(User, scope.UserId);
        Assert.Equal(tools.Context.RunId.Value.ToString(), scope.RunId);
        Assert.NotNull(scope.AgentId);
    }

    [Fact]
    public async Task AModelWithoutImageInputIsRefusedBeforeAnyBytesAreSent()
    {
        var run = new Vision("run-client", "run-model", supportsImages: false);
        var service = await ServiceAsync(new Clients(run), new TenantImageInputSettings());

        var result = await service.AnalyzeAsync(Tenant, Png, "image/png", null, "run-client", "run-model", Ct);

        Assert.Equal(ImageAnalysisStatus.ModelUnsupported, result.Status);
        Assert.Equal(0, run.Calls);
    }

    [Fact]
    public async Task ALongQuestionIsRefused()
    {
        var service = await ServiceAsync(new Clients(new Vision("c", "m", true)), new TenantImageInputSettings());

        var result = await service.AnalyzeAsync(Tenant, Png, "image/png", new string('x', 801), "c", "m", Ct);

        Assert.Equal(ImageAnalysisStatus.InvalidQuestion, result.Status);
    }

    [Fact]
    public async Task TheToolAnalyzesAnImageAttachedToTheRun()
    {
        var tools = await ToolsAsync(attached: "img-1");

        var json = await tools.Tools.AnalyzeImageAsync(tools.Context, "img-1", "what color?", Ct);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("a red jacket", doc.RootElement.GetProperty("analysis").GetString());
        Assert.Equal("img-1", doc.RootElement.GetProperty("mediaId").GetString());
        Assert.Equal("what color?", tools.Analysis.LastQuestion);
        Assert.Equal("run-client", tools.Analysis.LastClient);
    }

    [Fact]
    public async Task TheToolSaysWhenTheAnalysisWasCutOffInsteadOfReturningItAsComplete()
    {
        var tools = await ToolsAsync(attached: "img-1");
        tools.Analysis.Truncated = true;

        var json = await tools.Tools.AnalyzeImageAsync(tools.Context, "img-1", "q", Ct);

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
        var complete = await ToolsAsync(attached: "img-1");
        using var other = JsonDocument.Parse(await complete.Tools.AnalyzeImageAsync(complete.Context, "img-1", "q", Ct));
        Assert.False(other.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task TheToolRefusesAnImageThatIsNotAttachedToTheRunWithoutReadingIt()
    {
        var tools = await ToolsAsync(attached: "other");

        var error = await Assert.ThrowsAsync<ToolExecutionException>(() => tools.Tools.AnalyzeImageAsync(tools.Context, "img-1", null, Ct));

        Assert.Equal("image_not_found", error.ErrorCode);
        Assert.Equal(0, tools.Reader.Reads);
        Assert.Equal(0, tools.Analysis.Calls);
    }

    [Fact]
    public async Task TheToolRefusesAnotherUsersRun()
    {
        var tools = await ToolsAsync(attached: "img-1", runUser: "someone-else");

        var error = await Assert.ThrowsAsync<ToolExecutionException>(() => tools.Tools.AnalyzeImageAsync(tools.Context, "img-1", null, Ct));

        Assert.Equal(ToolErrorCodes.NotFound, error.ErrorCode);
        Assert.Equal(0, tools.Reader.Reads);
    }

    [Fact]
    public async Task TheToolReportsAUnsupportedVisionModelAsAnActionableError()
    {
        var tools = await ToolsAsync(attached: "img-1", status: ImageAnalysisStatus.ModelUnsupported);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(() => tools.Tools.AnalyzeImageAsync(tools.Context, "img-1", null, Ct));

        Assert.Equal("vision_model_unsupported", error.ErrorCode);
    }

    private static async Task<ImageAnalysisService> ServiceAsync(Clients clients, TenantImageInputSettings image)
    {
        var settings = new InMemorySystemSettingsStore();
        await settings.UpsertAsync(LariSystemSettings.CreateDefault(Tenant) with { ImageInput = image }, Ct);
        return new ImageAnalysisService(clients, settings);
    }

    private static async Task<(ImageTools Tools, ToolInvocationContext Context, FakeAnalysis Analysis, Reader Reader)> ToolsAsync(
        string attached, string runUser = User, ImageAnalysisStatus status = ImageAnalysisStatus.Ok)
    {
        var run = new AgentRun(AgentRunId.Create(), AgentId.Create(), AgentVersionId.Create(), AgentRunState.Running, "look", Tenant, DateTimeOffset.UtcNow)
        {
            UserId = runUser,
            ResolvedChatClientName = "run-client",
            ResolvedModelId = "run-model"
        };
        var runs = new InMemoryRunStore();
        await runs.CreateAsync(run, Ct);
        var analysis = new FakeAnalysis(status);
        var reader = new Reader();
        var tools = new ImageTools(new References(attached), reader, runs, analysis);
        return (tools, new ToolInvocationContext("t1", ImageTools.AnalyzeImageToolName, "{}", run.Id, Tenant) { UserId = User }, analysis, reader);
    }

    private sealed class References(string attached) : IRunMediaReferences
    {
        public Task<IReadOnlyList<MediaReference>> ListAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MediaReference>>([Make(attached)]);

        public Task<MediaReference?> FindAsync(string tenantId, AgentRunId runId, string mediaId, CancellationToken cancellationToken = default)
            => Task.FromResult<MediaReference?>(mediaId == attached ? Make(mediaId) : null);

        private static MediaReference Make(string id) => new(id, MediaReference.ImageKind, "image/png", 4, 1, 1, DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class Reader : IUserMediaContentReader
    {
        public int Reads { get; private set; }

        public Task<UserMediaContent> ReadAsync(string tenantId, string ownerUserId, string mediaId, long maxBytes, CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(new UserMediaContent(UserMediaContentStatus.Ok, Png, "image/png"));
        }
    }

    private sealed class FakeAnalysis(ImageAnalysisStatus status) : IImageAnalysisService
    {
        public int Calls { get; private set; }
        public bool Truncated { get; set; }
        public string? LastQuestion { get; private set; }
        public string? LastClient { get; private set; }
        public List<Lari.AI.Core.Billing.Domain.ModelCallAttribution?> Scopes { get; } = [];

        public Task<ImageAnalysisResult> AnalyzeAsync(
            string tenantId, ReadOnlyMemory<byte> image, string contentType, string? question,
            string? runClientName, string? runModelId, CancellationToken cancellationToken = default)
        {
            Calls++;
            Scopes.Add(Lari.AI.Core.Billing.Domain.ModelCallUsageScope.Current);
            LastQuestion = question;
            LastClient = runClientName;
            return Task.FromResult(status == ImageAnalysisStatus.Ok
                ? new ImageAnalysisResult(status, "a red jacket", "fake", runModelId, Truncated: Truncated)
                : new ImageAnalysisResult(status));
        }
    }

    private sealed class Recorder : Lari.AI.Core.Billing.Ports.IModelCallUsageRecorder
    {
        public List<(Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose Purpose, string? Model, UsageDetails? Usage)> Calls { get; } = [];

        public ValueTask RecordAsync(
            Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose purpose, string? provider, string? model, UsageDetails? usage,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((purpose, model, usage));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Clients(params Vision[] visions) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => visions.FirstOrDefault(v => v.Name == name);

        public IReadOnlyList<string> GetRegisteredClientNames() => visions.Select(v => v.Name).ToArray();

        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(visions.FirstOrDefault(v => v.Name == name) ?? visions[0]);
    }

    private sealed class Vision(string name, string model, bool supportsImages, UsageDetails? usage = null) : IChatClient, ILariModelProvider
    {
        public string Name => name;
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "a red jacket"))
            {
                Usage = usage ?? new UsageDetails { InputTokenCount = 200, OutputTokenCount = 20 }
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LariModelInfo>>(
                [new LariModelInfo(model, model, Capabilities: new Dictionary<string, bool> { ["image_input"] = supportsImages })]);

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, model)
                : serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
