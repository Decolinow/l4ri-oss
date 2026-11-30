using System.Text.Json;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime.Documents;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Models;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;
using ReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort;

namespace Lari.AI.Providers.Amazon.Tests.Chat;

/// <summary>Sampling parameters removed from newer Claude models, and the Nova 2 reasoning and structured-output handling.</summary>
public sealed class BedrockSamplingAndNovaTests
{
    private const string Schema = """{"type":"object","properties":{"label":{"type":"string"}},"required":["label"],"additionalProperties":false}""";
    private const string Nova2 = "us.amazon.nova-2-lite-v1:0";

    private static async Task<(ConverseRequest Request, ChatResponse Response)> SendAsync(string modelId, ChatOptions? chatOptions)
    {
        ConverseRequest? captured = null;
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime.Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConverseRequest request, CancellationToken _) =>
            {
                captured = request;
                return new ConverseResponse
                {
                    Output = new ConverseOutput { Message = new Message { Role = ConversationRole.Assistant, Content = [new ContentBlock { Text = "ok" }] } },
                    StopReason = new StopReason("end_turn")
                };
            });
        using var chat = new BedrockChatClient(new BedrockOptions { Region = "us-east-1", ModelId = modelId }, runtimeClient: runtime.Object);
        var response = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Hello")], chatOptions, TestContext.Current.CancellationToken);
        return (captured!, response);
    }

    private static ChatOptions Sampled() => new() { Temperature = 0.2f, TopP = 0.9f, TopK = 20, MaxOutputTokens = 500 };

    private static bool HasField(ConverseRequest request, string name) =>
        request.AdditionalModelRequestFields is { } fields && fields.IsDictionary() && fields.AsDictionary().ContainsKey(name);

    private static bool HasNote(ChatResponse response, string name) => response.AdditionalProperties?.ContainsKey(name) ?? false;

    [Theory]
    [InlineData("us.anthropic.claude-opus-4-7")]
    [InlineData("global.anthropic.claude-opus-4-8")]
    [InlineData("us.anthropic.claude-sonnet-5-5")]
    [InlineData("us.anthropic.claude-opus-5-5")]
    [InlineData("us.anthropic.claude-fable-5")]
    public async Task SamplingRemovedModels_DropTemperatureTopPAndTopK_WithThinkingOff(string modelId)
    {
        var (request, response) = await SendAsync(modelId, Sampled());

        Assert.Null(request.InferenceConfig.Temperature);
        Assert.Null(request.InferenceConfig.TopP);
        Assert.False(HasField(request, "top_k"));
        Assert.Equal(500, request.InferenceConfig.MaxTokens);
        Assert.True(HasNote(response, "lari.bedrock.sampling_dropped"));
    }

    [Theory]
    [InlineData("us.anthropic.claude-opus-4-7")]
    [InlineData("us.anthropic.claude-sonnet-5-5")]
    public async Task SamplingRemovedModels_DropSamplingWhenThinkingIsDisabledExplicitly(string modelId)
    {
        var options = Sampled();
        options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None };

        var (request, _) = await SendAsync(modelId, options);

        Assert.Null(request.InferenceConfig.Temperature);
        Assert.Null(request.InferenceConfig.TopP);
        Assert.False(HasField(request, "top_k"));
    }

    [Fact]
    public async Task OlderClaudeModels_StillGetTemperature_AndTopK()
    {
        var (request, response) = await SendAsync("us.anthropic.claude-opus-4-6", new ChatOptions { Temperature = 0.2f, TopK = 20 });

        Assert.Equal(0.2f, request.InferenceConfig.Temperature);
        Assert.True(HasField(request, "top_k"));
        Assert.False(HasNote(response, "lari.bedrock.sampling_dropped"));
    }

    [Fact]
    public async Task NoSamplingRequested_NoNote()
    {
        var (_, response) = await SendAsync("us.anthropic.claude-opus-4-7", new ChatOptions { MaxOutputTokens = 100 });

        Assert.False(HasNote(response, "lari.bedrock.sampling_dropped"));
    }

    [Fact]
    public void Rules_FlagSamplingRemoved_FromOpus47()
    {
        Assert.True(BedrockModelRules.For("anthropic.claude-opus-4-7").SamplingRemoved);
        Assert.True(BedrockModelRules.For("anthropic.claude-opus-4-8").SamplingRemoved);
        Assert.True(BedrockModelRules.For("anthropic.claude-haiku-5-0").SamplingRemoved);
        Assert.False(BedrockModelRules.For("anthropic.claude-opus-4-6").SamplingRemoved);
        Assert.False(BedrockModelRules.For("anthropic.claude-sonnet-4-5-20250929-v1:0").SamplingRemoved);
        Assert.False(BedrockModelRules.For("amazon.nova-2-lite-v1:0").SamplingRemoved);
    }

    // ---- Nova structured output (degraded to a prompt instruction) ----

    [Fact]
    public async Task Nova_SchemaRequest_IsDegradedToASystemInstruction_WithoutTextFormat()
    {
        var (request, response) = await SendAsync(Nova2, new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(Schema).RootElement.Clone(), "classification")
        });

        Assert.Null(request.OutputConfig?.TextFormat);
        var instruction = Assert.Single(request.System).Text;
        Assert.Contains("\"classification\"", instruction);
        Assert.Contains(Schema, instruction);
        Assert.True(HasNote(response, "lari.bedrock.structured_output_degraded"));
    }

    [Fact]
    public async Task Nova_PlainJsonRequest_GetsAJsonOnlyInstruction()
    {
        var (request, response) = await SendAsync("amazon.nova-pro-v1:0", new ChatOptions { ResponseFormat = ChatResponseFormat.Json });

        Assert.Null(request.OutputConfig?.TextFormat);
        Assert.Contains("JSON", Assert.Single(request.System).Text);
        Assert.True(HasNote(response, "lari.bedrock.structured_output_degraded"));
    }

    [Fact]
    public async Task Claude_SchemaRequest_StillUsesTextFormat_AndNoDegradeNote()
    {
        var (request, response) = await SendAsync("us.anthropic.claude-sonnet-4-6", new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(Schema).RootElement.Clone(), "classification")
        });

        Assert.Equal(OutputFormatType.Json_schema, request.OutputConfig.TextFormat.Type);
        Assert.True(request.System is null || request.System.Count == 0);
        Assert.False(HasNote(response, "lari.bedrock.structured_output_degraded"));
    }

    // ---- Nova reasoning ----

    [Theory]
    [InlineData(ReasoningEffort.Low, "low")]
    [InlineData(ReasoningEffort.Medium, "medium")]
    [InlineData(ReasoningEffort.High, "high")]
    [InlineData(ReasoningEffort.ExtraHigh, "high")]
    public async Task Nova2_ReasoningEffort_BecomesReasoningConfig(ReasoningEffort effort, string expected)
    {
        var (request, _) = await SendAsync(Nova2, new ChatOptions { Reasoning = new ReasoningOptions { Effort = effort } });

        var config = request.AdditionalModelRequestFields.AsDictionary()["reasoningConfig"].AsDictionary();
        Assert.Equal("enabled", config["type"].AsString());
        Assert.Equal(expected, config["maxReasoningEffort"].AsString());
    }

    [Fact]
    public async Task Nova2_HighEffort_DropsSampling_ButLowEffortKeepsIt()
    {
        var high = Sampled();
        high.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High };
        var (highRequest, highResponse) = await SendAsync(Nova2, high);
        Assert.Null(highRequest.InferenceConfig.Temperature);
        Assert.Null(highRequest.InferenceConfig.TopP);
        Assert.False(HasField(highRequest, "top_k"));
        Assert.True(HasNote(highResponse, "lari.bedrock.sampling_dropped"));

        var low = Sampled();
        low.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low };
        var (lowRequest, _) = await SendAsync(Nova2, low);
        Assert.Equal(0.2f, lowRequest.InferenceConfig.Temperature);
    }

    [Fact]
    public async Task Nova2_ReasoningNone_AndNova1_SendNoReasoningConfig()
    {
        var (off, _) = await SendAsync(Nova2, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });
        Assert.False(HasField(off, "reasoningConfig"));

        var (nova1, _) = await SendAsync("amazon.nova-pro-v1:0", new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High } });
        Assert.False(HasField(nova1, "reasoningConfig"));
    }
}
