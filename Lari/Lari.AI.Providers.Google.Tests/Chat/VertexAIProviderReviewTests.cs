using Google.Api.Gax.Grpc;
using Google.Cloud.AIPlatform.V1;
using Google.Protobuf.WellKnownTypes;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.AI;
using Moq;
using System.Text.Json;
using Xunit;
using ProtobufValue = Google.Protobuf.WellKnownTypes.Value;

namespace Lari.AI.Providers.Google.Tests.Chat;

/// <summary>Tool schema pass-through, request model id on usage, thinking config and tool failures of the Vertex client.</summary>
public sealed class VertexAIProviderReviewTests
{
    private const string ModuleModel = "gemini-3.5-flash-lite";
    private const string AgentModel = "gemini-3.5-pro";

    private static VertexAIChatClient Client(Mock<PredictionServiceClient> prediction)
        => new(new VertexAIOptions { ProjectId = "p", Location = "us-central1", ModelId = ModuleModel },
            prediction.Object, new Mock<ModelServiceClient>().Object);

    private static Mock<PredictionServiceClient> Returning(GenerateContentResponse response, Action<GenerateContentRequest>? capture = null)
    {
        var mock = new Mock<PredictionServiceClient>();
        mock.Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GenerateContentRequest request, CancellationToken _) =>
            {
                capture?.Invoke(request);
                return response;
            });
        return mock;
    }

    private static GenerateContentResponse Text(string text, string? modelVersion = null) => new()
    {
        ModelVersion = modelVersion ?? string.Empty,
        Candidates = { new Candidate { FinishReason = Candidate.Types.FinishReason.Stop, Content = new Content { Role = "model", Parts = { new Part { Text = text } } } } },
        UsageMetadata = new GenerateContentResponse.Types.UsageMetadata { PromptTokenCount = 3, CandidatesTokenCount = 2, TotalTokenCount = 5 }
    };

    private static async IAsyncEnumerable<GenerateContentResponse> ToAsync(IEnumerable<GenerateContentResponse> responses)
    {
        foreach (var response in responses)
        {
            yield return response;
            await Task.Yield();
        }
    }

    private static async Task<GenerateContentRequest> CaptureAsync(ChatOptions options)
    {
        GenerateContentRequest? captured = null;
        await Client(Returning(Text("ok"), r => captured = r))
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, TestContext.Current.CancellationToken);
        return captured!;
    }

    // ---- Tool schema ----

    private const string RichSchema = """
    {
      "type": "object",
      "properties": {
        "name": { "type": ["string", "null"], "description": "Optional name" },
        "unit": { "type": "string", "enum": ["c", "f"] },
        "address": { "$ref": "#/$defs/Address" },
        "orders": { "type": "array", "items": { "type": "object", "properties": { "id": { "type": "integer" } }, "required": ["id"] } },
        "kind": { "const": "fixed" },
        "choice": { "oneOf": [ { "type": "string" }, { "type": "integer" } ] }
      },
      "required": ["unit"],
      "$defs": { "Address": { "type": "object", "properties": { "city": { "type": "string" } } } }
    }
    """;

    [Fact]
    public async Task ToolSchemaIsSentAsParametersJsonSchema_WithNullableRefOneOfAndConstIntact()
    {
        var request = await CaptureAsync(new ChatOptions { Tools = [new SchemaFunction("lookup", JsonDocument.Parse(RichSchema).RootElement.Clone())] });

        var declaration = request.Tools.Single().FunctionDeclarations.Single();
        Assert.Null(declaration.Parameters);
        var root = declaration.ParametersJsonSchema.StructValue.Fields;
        var properties = root["properties"].StructValue.Fields;
        Assert.Equal(["string", "null"], properties["name"].StructValue.Fields["type"].ListValue.Values.Select(v => v.StringValue));
        Assert.Equal(["c", "f"], properties["unit"].StructValue.Fields["enum"].ListValue.Values.Select(v => v.StringValue));
        Assert.Equal("#/$defs/Address", properties["address"].StructValue.Fields["$ref"].StringValue);
        Assert.Equal("city", root["$defs"].StructValue.Fields["Address"].StructValue.Fields["properties"].StructValue.Fields.Keys.Single());
        Assert.Equal("integer", properties["orders"].StructValue.Fields["items"].StructValue.Fields["properties"].StructValue.Fields["id"].StructValue.Fields["type"].StringValue);
        Assert.Equal("fixed", properties["kind"].StructValue.Fields["const"].StringValue);
        Assert.Equal(2, properties["choice"].StructValue.Fields["oneOf"].ListValue.Values.Count);
        Assert.Equal("unit", root["required"].ListValue.Values.Single().StringValue);
    }

    [Fact]
    public async Task AFunctionWithoutParametersSendsNoSchema()
    {
        var request = await CaptureAsync(new ChatOptions { Tools = [new SchemaFunction("ping", JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone())] });

        var declaration = request.Tools.Single().FunctionDeclarations.Single();
        Assert.Null(declaration.Parameters);
        Assert.Null(declaration.ParametersJsonSchema);
    }

    // ---- Model id ----

    [Fact]
    public async Task ResponseAndStreamingUpdatesCarryTheRequestedModel_NotTheModuleDefaultOrModelVersion()
    {
        var chatOptions = new ChatOptions { ModelId = AgentModel };

        var response = await Client(Returning(Text("ok", AgentModel + "-001")))
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], chatOptions, TestContext.Current.CancellationToken);
        Assert.Equal(AgentModel, response.ModelId);

        var stream = new Mock<PredictionServiceClient>();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in Client(stream).GetStreamingResponseAsync(
            ToAsync([Text("a", AgentModel + "-001"), Text("b", AgentModel + "-001")]), TestContext.Current.CancellationToken, AgentModel))
        {
            updates.Add(update);
        }

        Assert.NotEmpty(updates.SelectMany(u => u.Contents.OfType<UsageContent>()));
        Assert.All(updates, u => Assert.Equal(AgentModel, u.ModelId));
    }

    [Fact]
    public async Task WithoutAnAgentModelTheModuleDefaultIsUsed()
    {
        var response = await Client(Returning(Text("ok", "something-else")))
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(ModuleModel, response.ModelId);
    }

    // ---- Thinking ----

    [Fact]
    public async Task EffortAlone_DoesNotRequestThoughtSummaries_AndSetsALevelOnGemini3()
    {
        var request = await CaptureAsync(new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low } });

        var thinking = request.GenerationConfig.ThinkingConfig;
        Assert.False(thinking.IncludeThoughts);
        Assert.Equal(GenerationConfig.Types.ThinkingConfig.Types.ThinkingLevel.Low, thinking.ThinkingLevel);
        Assert.False(thinking.HasThinkingBudget);
    }

    [Theory]
    [InlineData(ReasoningOutput.Summary, true)]
    [InlineData(ReasoningOutput.Full, true)]
    [InlineData(ReasoningOutput.None, false)]
    public async Task ThoughtSummariesAreRequestedOnlyForSummaryOrFull(ReasoningOutput output, bool expected)
    {
        var request = await CaptureAsync(new ChatOptions { Reasoning = new ReasoningOptions { Output = output } });

        Assert.Equal(expected, request.GenerationConfig.ThinkingConfig.IncludeThoughts);
    }

    [Fact]
    public async Task ReasoningWithNeitherEffortNorOutput_SendsNoThinkingConfig()
    {
        var request = await CaptureAsync(new ChatOptions { Reasoning = new ReasoningOptions() });

        Assert.Null(request.GenerationConfig);
    }

    [Theory]
    [InlineData("gemini-2.5-flash", ReasoningEffort.None, 0)]
    [InlineData("gemini-2.5-pro", ReasoningEffort.None, 128)]
    [InlineData("gemini-2.5-flash", ReasoningEffort.Low, 1024)]
    [InlineData("gemini-2.5-flash", ReasoningEffort.Medium, 8192)]
    [InlineData("gemini-2.5-pro", ReasoningEffort.High, 24576)]
    [InlineData("gemini-2.5-pro", ReasoningEffort.ExtraHigh, 32768)]
    public void Gemini25_GetsATokenBudgetNotALevel(string model, ReasoningEffort effort, int budget)
    {
        var request = new GenerateContentRequest();

        VertexAIChatClient.ApplyGenerationConfig(request, new ChatOptions { Reasoning = new ReasoningOptions { Effort = effort } }, model);

        var thinking = request.GenerationConfig.ThinkingConfig;
        Assert.Equal(budget, thinking.ThinkingBudget);
        Assert.Equal(GenerationConfig.Types.ThinkingConfig.Types.ThinkingLevel.Unspecified, thinking.ThinkingLevel);
        Assert.False(thinking.IncludeThoughts);
    }

    // ---- Tool failure ----

    [Fact]
    public async Task AFailedToolIsReportedToTheModelAsAnError()
    {
        GenerateContentRequest? captured = null;
        var call = new FunctionCallContent("c1", "lookup", new Dictionary<string, object?> { ["q"] = "x" });
        await Client(Returning(Text("ok"), r => captured = r)).GetResponseAsync(
            [
                new ChatMessage(ChatRole.User, "go"),
                new ChatMessage(ChatRole.Assistant, [call]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", null) { Exception = new InvalidOperationException("backend down") }])
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        var response = captured!.Contents.SelectMany(c => c.Parts).Single(p => p.FunctionResponse != null).FunctionResponse;
        Assert.Equal("lookup", response.Name);
        Assert.Equal("backend down", response.Response.Fields["error"].StringValue);
        Assert.False(response.Response.Fields.ContainsKey("result"));
    }

    private sealed class SchemaFunction(string name, JsonElement schema) : AIFunction
    {
        public override string Name => name;
        public override string Description => "test";
        public override JsonElement JsonSchema => schema;
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) => ValueTask.FromResult<object?>("ok");
    }
}
