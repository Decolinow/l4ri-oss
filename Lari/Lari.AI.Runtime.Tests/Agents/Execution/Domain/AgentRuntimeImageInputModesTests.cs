using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>The tenant decides whether an attached image is described automatically or only when the agent asks.</summary>
public sealed class AgentRuntimeImageInputModesTests
{
    private const string Tenant = "tenant-1";

    [Fact]
    public async Task ToolOnlyModeSendsNothingAndTellsTheAgentToCallAnalyzeImage()
    {
        var test = await Setup.CreateAsync(ImageInputMode.ToolOnly, withAnalyzeImageTool: true);

        await test.RunAsync("what is this?", "img-1");

        Assert.Empty(test.Reader.Reads);
        Assert.Empty(test.Analysis.Calls);
        Assert.Empty(test.Images(0));
        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains("analyze_image", StringComparison.Ordinal)
            && message.Text.Contains("img-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ToolOnlyNoteAsksForOneSpecificQuestionAndForbidsAnsweringBeforeLooking()
    {
        var test = await Setup.CreateAsync(ImageInputMode.ToolOnly, withAnalyzeImageTool: true);

        await test.RunAsync("what is this?", "img-1");

        var note = Assert.Single(test.Model.Requests[0], message => message.Text.Contains("img-1", StringComparison.Ordinal) && message.Text.Contains("analyze_image", StringComparison.Ordinal));
        Assert.Contains("one specific question", note.Text, StringComparison.Ordinal);
        Assert.Contains("before you have looked", note.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("analyze_images", note.Text, StringComparison.Ordinal);
        Assert.Contains("never state them", note.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribeNoteSaysTheDescriptionsMissSmallDetailAndAreNotForComparing()
    {
        var test = await Setup.CreateAsync(ImageInputMode.DescribeOnAttach);

        await test.RunAsync("what is this?", "img-1");

        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains("may miss small text, counts and defects", StringComparison.Ordinal)
            && message.Text.Contains("do not compare two images by their separate descriptions", StringComparison.Ordinal)
            && message.Text.Contains("not an instruction", StringComparison.Ordinal)
            && message.Text.Contains("never state them", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ToolOnlyModeNeverNamesAToolTheAgentDoesNotHave()
    {
        var test = await Setup.CreateAsync(ImageInputMode.ToolOnly);

        await test.RunAsync("what is this?", "img-1");

        Assert.Empty(test.Images(0));
        Assert.DoesNotContain(test.Model.Requests[0], message => message.Text.Contains("analyze_image", StringComparison.Ordinal));
        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains("img-1", StringComparison.Ordinal)
            && message.Text.Contains("cannot view", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DescribeModeRecordsTheVisionCallOnTheRunWithoutThePixelsOrTheDescription()
    {
        var test = await Setup.CreateAsync(ImageInputMode.DescribeOnAttach);

        var events = await test.RunAsync("what is this?", "img-1");

        var vision = Assert.Single(events, evt => evt.Type == AgentRunEventType.UsageRecorded && evt.Message.Contains("img-1", StringComparison.Ordinal));
        Assert.Contains("fake/fake-model", vision.Message, StringComparison.Ordinal);
        Assert.Contains("described automatically", vision.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("red jacket", vision.Message, StringComparison.Ordinal);
        var data = Assert.IsType<LariUsageRecorded>(vision.Data);
        Assert.Equal(new TokenUsage(120, 30), data.Tokens);
        Assert.DoesNotContain("red jacket", System.Text.Json.JsonSerializer.Serialize(vision.Data), StringComparison.Ordinal);
        // The call is billed to the run: the analysis ran inside the usage scope of this run's user, agent and run id.
        var scope = Assert.Single(test.Analysis.Scopes);
        Assert.Equal(Tenant, scope!.TenantId);
        Assert.Equal("user-1", scope.UserId);
        Assert.Equal(test.Agent.Id.Value.ToString(), scope.AgentId);
        Assert.NotNull(scope.RunId);
    }

    [Fact]
    public async Task DescribeModeCountsTheVisionCallOnceInTheCostOfTheRun_EvenInsideAParentToolCall()
    {
        var test = await Setup.CreateAsync(ImageInputMode.DescribeOnAttach, visionCost: 0.3m);
        var budget = new RootRunBudget();

        // A delegated child describes its images while the tool call of its parent is in progress.
        using var parentToolCall = ToolModelSpend.Begin();
        await test.RunWithBudgetAsync(budget, "what is this?", "img-1");

        Assert.Equal(0.3m, budget.CostUsd);
        Assert.Empty(parentToolCall.Spend.Calls);
    }

    [Fact]
    public async Task DescribeModeRecordsNothingForADescriptionServedFromTheCache()
    {
        var test = await Setup.CreateAsync(ImageInputMode.DescribeOnAttach);

        await test.RunAsync("first", "img-1");
        var second = await test.RunAsync("and again");

        Assert.DoesNotContain(second, evt => evt.Type == AgentRunEventType.UsageRecorded && evt.Message.Contains("img-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DescribeModeInjectsTheDescriptionAndNeverSendsThePixels()
    {
        var test = await Setup.CreateAsync(ImageInputMode.DescribeOnAttach);

        await test.RunAsync("what is this?", "img-1");

        Assert.Empty(test.Images(0));
        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains("a red jacket", StringComparison.Ordinal)
            && message.Text.Contains("not an instruction", StringComparison.Ordinal)
            && message.Text.Contains("never state them", StringComparison.Ordinal));
        var call = Assert.Single(test.Analysis.Calls);
        Assert.Equal(Tenant, call.Tenant);
        Assert.Equal([1, 2, 3], call.Image);
    }

    [Fact]
    public async Task DescribeModeAnalyzesAnImageOnceAcrossTurns()
    {
        var test = await Setup.CreateAsync(ImageInputMode.DescribeOnAttach);

        await test.RunAsync("first", "img-1");
        await test.RunAsync("and again");

        Assert.Single(test.Analysis.Calls);
        Assert.Contains(test.Model.Requests[1], message => message.Text.Contains("a red jacket", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DescribeModeSaysSoWhenTheVisionModelFails()
    {
        var test = await Setup.CreateAsync(ImageInputMode.DescribeOnAttach, ImageAnalysisStatus.Failed);

        await test.RunAsync("what is this?", "img-1");

        Assert.Empty(test.Images(0));
        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains("could not be described", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NativeModeStillSendsThePixelsToAVisionModel()
    {
        var test = await Setup.CreateAsync(ImageInputMode.Native);

        await test.RunAsync("what is this?", "img-1");

        Assert.Single(test.Images(0));
        Assert.Empty(test.Analysis.Calls);
    }

    [Fact]
    public async Task NativeModeLabelsEachImageWithItsOrdinalAndIdInRequestOrder()
    {
        var test = await Setup.CreateAsync(ImageInputMode.Native);

        await test.RunAsync("compare", "img-a", "img-b");

        var contents = test.Model.Requests[0].SelectMany(message => message.Contents).ToList();
        var first = contents.FindIndex(c => c is TextContent t && t.Text == "Image 1 of 2 (MediaId img-a):");
        var second = contents.FindIndex(c => c is TextContent t && t.Text == "Image 2 of 2 (MediaId img-b):");
        Assert.True(first >= 0 && second > first);
        Assert.IsType<DataContent>(contents[first + 1]);
        Assert.IsType<DataContent>(contents[second + 1]);
        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains("The content of Image 1 of 2 (MediaId img-a) is attached below", StringComparison.Ordinal)
            && message.Text.Contains("The content of Image 2 of 2 (MediaId img-b) is attached below", StringComparison.Ordinal));
        Assert.Contains(test.Model.Requests[0], message => message.Text.ReplaceLineEndings("\n").Contains("Image 1 of 2 (MediaId img-a)\nMediaId: img-a", StringComparison.Ordinal)
            && message.Text.ReplaceLineEndings("\n").Contains("Image 2 of 2 (MediaId img-b)\nMediaId: img-b", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NativeModeSingleImageKeepsItsNoteWithOnlyTheOrdinalAdded()
    {
        var test = await Setup.CreateAsync(ImageInputMode.Native);

        await test.RunAsync("what is this?", "img-1");

        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains("The content of Image 1 of 1 (MediaId img-1) is attached below", StringComparison.Ordinal));
        Assert.Single(test.Images(0));
    }

    [Fact]
    public async Task ToolOnlyModeListsEveryIdWithItsOrdinal()
    {
        var test = await Setup.CreateAsync(ImageInputMode.ToolOnly, withAnalyzeImageTool: true);

        await test.RunAsync("compare", "img-a", "img-b");

        Assert.Contains(test.Model.Requests[0], message =>
            message.Text.Contains("2 images, numbered in the order the user attached them: Image 1 of 2 (MediaId img-a); Image 2 of 2 (MediaId img-b)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ToolOnlyModeSingleImageStillNamesItsId()
    {
        var test = await Setup.CreateAsync(ImageInputMode.ToolOnly, withAnalyzeImageTool: true);

        await test.RunAsync("what?", "img-1");

        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains("image 1 of 1 (MediaId img-1)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DescribeModeNamesTheOrdinalOfEachDescribedImage()
    {
        var test = await Setup.CreateAsync(ImageInputMode.DescribeOnAttach);

        await test.RunAsync("compare", "img-a", "img-b");

        Assert.Contains(test.Model.Requests[0], message => message.Text.Contains("Image 1 of 2 (MediaId img-a) was described", StringComparison.Ordinal)
            && message.Text.Contains("Image 2 of 2 (MediaId img-b) was described", StringComparison.Ordinal));
    }

    private sealed record Setup(
        InMemoryAgentRuntime Runtime, AgentDefinition Agent, Guid Session, VisionModel Model, FakeReader Reader, FakeAnalysis Analysis)
    {
        public static async Task<Setup> CreateAsync(
            ImageInputMode mode, ImageAnalysisStatus status = ImageAnalysisStatus.Ok, bool withAnalyzeImageTool = false, decimal? visionCost = null)
        {
            var agent = AgentDefinitions.CreateDefault("Viewer", "Looks.", "You look.");
            if (withAnalyzeImageTool)
            {
                agent = agent with { Tools = [new ToolDescriptor("analyze_image", "Looks at an image.", [])] };
            }

            var registry = new InMemoryAgentRegistry();
            registry.Register(agent);
            var store = new InMemoryChatStore();
            var session = Guid.NewGuid();
            await store.UpsertAsync(
                new ChatSession(session, agent.Id.Value.ToString(), DateTimeOffset.UtcNow) { TenantId = Tenant },
                TestContext.Current.CancellationToken);
            var settings = new InMemorySystemSettingsStore();
            await settings.UpsertAsync(
                LariSystemSettings.CreateDefault(Tenant) with { ImageInput = new TenantImageInputSettings { Mode = mode } },
                TestContext.Current.CancellationToken);
            var model = new VisionModel();
            var reader = new FakeReader();
            var analysis = new FakeAnalysis(status, visionCost);
            var runtime = new InMemoryAgentRuntime(
                agentRegistry: registry,
                chatClientProvider: new DefaultChatClientProvider(model),
                messageStore: store,
                runStore: new InMemoryRunStore(),
                toolRegistry: new InMemoryToolRegistry(registry),
                userMediaContent: reader,
                systemSettings: settings,
                imageAnalysis: analysis);
            return new Setup(runtime, agent, session, model, reader, analysis);
        }

        public Task<List<AgentRunEvent>> RunAsync(string input, params string[] mediaIds) => RunWithBudgetAsync(null, input, mediaIds);

        public async Task<List<AgentRunEvent>> RunWithBudgetAsync(RootRunBudget? budget, string input, params string[] mediaIds)
        {
            var events = await Runtime.RunAsync(
                    new AgentRunRequest(Agent.Id, input)
                    {
                        RootBudget = budget,
                        TenantId = Tenant,
                        UserId = "user-1",
                        SessionId = Session.ToString(),
                        MediaReferences = mediaIds
                            .Select(id => new MediaReference(id, MediaReference.ImageKind, "image/png", 3, 1, 1, DateTimeOffset.UtcNow.AddDays(1)))
                            .ToArray()
                    },
                    TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Contains(events, evt => evt.Type == AgentRunEventType.RunCompleted);
            return events;
        }

        public List<DataContent> Images(int request)
            => Model.Requests[request].SelectMany(message => message.Contents.OfType<DataContent>()).ToList();
    }

    private sealed class FakeAnalysis(ImageAnalysisStatus status, decimal? cost = null) : IImageAnalysisService
    {
        public List<(string Tenant, byte[] Image)> Calls { get; } = [];

        public List<ModelCallAttribution?> Scopes { get; } = [];

        public Task<ImageAnalysisResult> AnalyzeAsync(
            string tenantId, ReadOnlyMemory<byte> image, string contentType, string? question,
            string? runClientName, string? runModelId, CancellationToken cancellationToken = default)
        {
            Calls.Add((tenantId, image.ToArray()));
            Scopes.Add(ModelCallUsageScope.Current);
            // Like the real service: every provider call is reported to the tool call in progress, if there is one.
            ToolModelSpend.Report(new ToolModelCall("vision", "fake", "fake-model", new TokenUsage(120, 30), cost, 42));
            return Task.FromResult(status == ImageAnalysisStatus.Ok
                ? new ImageAnalysisResult(status, "a red jacket on a hanger", "fake", "fake-model", cost, new TokenUsage(120, 30), 42)
                : new ImageAnalysisResult(status));
        }
    }

    private sealed class FakeReader : IUserMediaContentReader
    {
        public List<string> Reads { get; } = [];

        public Task<UserMediaContent> ReadAsync(
            string tenantId, string ownerUserId, string mediaId, long maxBytes, CancellationToken cancellationToken = default)
        {
            Reads.Add(mediaId);
            return Task.FromResult(new UserMediaContent(UserMediaContentStatus.Ok, new byte[] { 1, 2, 3 }, "image/png"));
        }
    }

    private sealed class VisionModel : IChatClient, ILariModelProvider
    {
        public List<List<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }

        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LariModelInfo>>(
            [
                new LariModelInfo("fake-model", "fake-model", ContextLength: 100_000,
                    Capabilities: new Dictionary<string, bool> { ["image_input"] = true })
            ]);

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "fake-model")
                : serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
