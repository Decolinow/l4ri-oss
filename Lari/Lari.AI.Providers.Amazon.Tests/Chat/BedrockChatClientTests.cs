using Amazon;
using Amazon.Bedrock;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Amazon.Runtime.Documents;
using Amazon.Runtime.EventStreams;
using Amazon.Runtime.EventStreams.Internal;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Microsoft.Extensions.AI;
using Moq;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Chat;

/// <summary>
/// Contract tests for <see cref="BedrockChatClient"/>:
/// request building (system prompt, tools, inference config, guardrails), response
/// mapping, streaming via a fake event-stream decoder that drives the real
/// <see cref="ConverseStreamOutput"/>, and error normalization. No network.
/// </summary>
public sealed class BedrockChatClientTests
{
    // ---- Request building ----

    [Fact]
    public async Task GetResponseAsync_BuildsConverseRequestWithSystemToolsInferenceAndGuardrails()
    {
        ConverseRequest? captured = null;
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConverseRequest request, CancellationToken ct) =>
            {
                captured = request;
                return OkResponse();
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1",
            GuardrailId = "gr-1",
            GuardrailVersion = "1"
        }, runtimeClient: runtime.Object);

        await chat.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, "You are a helpful assistant."),
                new ChatMessage(ChatRole.Assistant, "Echo"),
                new ChatMessage(ChatRole.User, "Hello"),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "42")])
            ],
            new ChatOptions
            {
                Temperature = 0.4f,
                TopP = 0.9f,
                TopK = 40,
                MaxOutputTokens = 512,
                StopSequences = ["STOP"],
                Tools = [WeatherFunction()],
                ToolMode = new RequiredChatToolMode("get_weather")
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(captured);
        Assert.Equal("amazon.titan-text-express-v1", captured!.ModelId);

        // System prompt goes to request.System and never becomes a message turn.
        var system = Assert.Single(captured.System);
        Assert.Equal("You are a helpful assistant.", system.Text);

        // Converse needs alternating roles: the user turn and the tool result that follows it are one turn, tool results first.
        Assert.Equal(2, captured.Messages.Count);
        Assert.Equal(ConversationRole.Assistant, captured.Messages[0].Role);
        Assert.Equal("Echo", captured.Messages[0].Content[0].Text);
        Assert.Equal(ConversationRole.User, captured.Messages[1].Role);
        Assert.Equal("c1", captured.Messages[1].Content[0].ToolResult.ToolUseId);
        Assert.Equal("Hello", captured.Messages[1].Content[1].Text);

        var inference = captured.InferenceConfig;
        Assert.Equal(512, inference.MaxTokens);
        Assert.Equal(0.4f, inference.Temperature);
        Assert.Equal(0.9f, inference.TopP);
        Assert.Equal(new[] { "STOP" }, inference.StopSequences);

        // topK is not native to Converse; it travels via additional fields.
        var additional = captured.AdditionalModelRequestFields;
        Assert.Equal(40, additional.AsDictionary()["top_k"].AsInt());

        var tool = Assert.Single(captured.ToolConfig!.Tools);
        Assert.Equal("get_weather", tool.ToolSpec.Name);
        Assert.NotEqual(default, tool.ToolSpec.InputSchema.Json);
        Assert.Equal("get_weather", captured.ToolConfig!.ToolChoice!.Tool.Name);

        Assert.Equal("gr-1", captured.GuardrailConfig!.GuardrailIdentifier);
        Assert.Equal("1", captured.GuardrailConfig.GuardrailVersion);
    }

    [Fact]
    public async Task GetResponseAsync_UsesModelIdFromChatOptionsWhenProvided()
    {
        ConverseRequest? captured = null;
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConverseRequest request, CancellationToken ct) =>
            {
                captured = request;
                return OkResponse();
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            new ChatOptions { ModelId = "amazon.nova-pro-v1" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("amazon.nova-pro-v1", captured!.ModelId);
    }

    [Fact]
    public async Task GetResponseAsync_BuildsConverseStreamRequestWithSystemAndGuardrails()
    {
        ConverseStreamRequest? captured = null;
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConverseStreamRequest request, CancellationToken ct) =>
            {
                captured = request;
                return new ConverseStreamResponse
                {
                    Stream = new ConverseStreamOutput(
                        new MemoryStream(new byte[] { 0 }),
                        new FakeEventStreamDecoder([Message("messageStop", """{"stopReason":"end_turn"}""")]))
                };
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1",
            GuardrailId = "gr-1",
            GuardrailVersion = "DRAFT"
        }, runtimeClient: runtime.Object);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chat.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.System, "Be concise."), new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.NotNull(captured);
        var system = Assert.Single(captured!.System);
        Assert.Equal("Be concise.", system.Text);
        Assert.Single(captured.Messages);
        Assert.Equal(ConversationRole.User, captured.Messages[0].Role);
        Assert.Equal("gr-1", captured.GuardrailConfig!.GuardrailIdentifier);
        Assert.Equal("DRAFT", captured.GuardrailConfig.GuardrailVersion);
    }

    // ---- Response mapping ----

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("model_context_window_exceeded")]
    public async Task GetResponseAsync_DropsTheToolCallTheOutputCeilingCut_AndKeepsTheEarlierOnes(string stopReason)
    {
        static ContentBlock Call(string id, string name) => new()
        {
            ToolUse = new ToolUseBlock { ToolUseId = id, Name = name, Input = Document.FromObject(new Dictionary<string, object?> { ["city"] = "Pa" }) }
        };
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseResponse
            {
                Output = new ConverseOutput
                {
                    Message = new Message { Role = ConversationRole.Assistant, Content = [Call("tool_1", "first"), Call("tool_2", "second")] }
                },
                StopReason = new StopReason(stopReason)
            });
        var chat = new BedrockChatClient(new BedrockOptions { Region = "us-east-1", ModelId = "amazon.titan-text-express-v1" }, runtimeClient: runtime.Object);

        var response = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.Equal("tool_1", Assert.Single(response.Messages.First().Contents.OfType<FunctionCallContent>()).CallId);
        Assert.Equal("second", response.AdditionalProperties!["lari.bedrock.truncated_tool_call"]);
    }

    [Fact]
    public async Task GetResponseAsync_MapsTextToolUseUsageAndResponseId()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseResponse
            {
                Output = new ConverseOutput
                {
                    Message = new Message
                    {
                        Role = ConversationRole.Assistant,
                        Content =
                        [
                            new ContentBlock { Text = "Looking up the weather." },
                            new ContentBlock
                            {
                                ToolUse = new ToolUseBlock
                                {
                                    ToolUseId = "tool_1",
                                    Name = "get_weather",
                                    Input = Document.FromObject(new Dictionary<string, object?> { ["city"] = "Paris" })
                                }
                            }
                        ]
                    }
                },
                StopReason = new StopReason("tool_use"),
                Usage = new TokenUsage { InputTokens = 12, OutputTokens = 4, TotalTokens = 16 },
                ResponseMetadata = new ResponseMetadata { RequestId = "req-1" }
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        var response = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "What's the weather in Paris?")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Looking up the weather.", response.Text);
        Assert.Equal("amazon.titan-text-express-v1", response.ModelId);
        Assert.Equal("req-1", response.ResponseId);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);

        var toolCall = Assert.Single(response.Messages.First().Contents.OfType<FunctionCallContent>());
        Assert.Equal("tool_1", toolCall.CallId);
        Assert.Equal("get_weather", toolCall.Name);
        Assert.Equal("Paris", toolCall.Arguments!["city"]);

        Assert.Equal(12, response.Usage?.InputTokenCount);
        Assert.Equal(4, response.Usage?.OutputTokenCount);
        Assert.Equal(16, response.Usage?.TotalTokenCount);
    }

    [Fact]
    public async Task GetResponseAsync_ReportsUncachedInputAndSurfacesCacheWriteTokens()
    {
        // Converse inputTokens already excludes cacheReadInputTokens and cacheWriteInputTokens,
        // so InputTokenCount is the uncached input as-is. Cache writes must not be dropped.
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseResponse
            {
                Output = new ConverseOutput
                {
                    Message = new Message
                    {
                        Role = ConversationRole.Assistant,
                        Content = [new ContentBlock { Text = "Cached." }]
                    }
                },
                StopReason = new StopReason("end_turn"),
                Usage = new TokenUsage
                {
                    InputTokens = 12,
                    OutputTokens = 4,
                    TotalTokens = 816,
                    CacheReadInputTokens = 500,
                    CacheWriteInputTokens = 300
                },
                ResponseMetadata = new ResponseMetadata { RequestId = "req-cache" }
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "anthropic.claude-3-5-sonnet-20240620-v1:0"
        }, runtimeClient: runtime.Object);

        var response = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(12, response.Usage?.InputTokenCount);
        Assert.Equal(500, response.Usage?.CachedInputTokenCount);
        Assert.Equal(300L, response.Usage?.AdditionalCounts?["cache_write_input_tokens"]);
    }

    [Fact]
    public async Task GetResponseAsync_WhenOutputHasNoMessage_ReturnsEmptyAssistantMessage()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseResponse
            {
                Output = new ConverseOutput(),
                StopReason = new StopReason("end_turn"),
                ResponseMetadata = new ResponseMetadata { RequestId = "req-1" }
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        var response = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(string.Empty, response.Text);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal("req-1", response.ResponseId);
    }

    // ---- Streaming ----

    [Fact]
    public async Task GetStreamingResponseAsync_EmitsTextUpdatesStopReasonAndFinalUsage()
    {
        var stream = new ConverseStreamOutput(
            new MemoryStream(new byte[] { 0 }),
            new FakeEventStreamDecoder(
            [
                Message("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"type":"text","text":"Ol"}}"""),
                Message("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"type":"text","text":"á"}}"""),
                Message("messageStop", """{"stopReason":"end_turn"}"""),
                Message("metadata", """{"usage":{"inputTokens":10,"outputTokens":5,"totalTokens":15}}""")
            ]));
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseStreamResponse
            {
                Stream = stream,
                ResponseMetadata = new ResponseMetadata { RequestId = "req-1" }
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        var updates = await CollectStreamingUpdates(chat, TestContext.Current.CancellationToken);

        var text = string.Concat(
            updates.SelectMany(u => u.Contents.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal("Olá", text);

        var stop = updates.First(u => u.FinishReason != null);
        Assert.Equal(ChatFinishReason.Stop, stop.FinishReason);
        Assert.Equal("req-1", stop.ResponseId);

        var usage = updates.SelectMany(u => u.Contents.OfType<UsageContent>()).Single();
        Assert.Equal(10, usage.Details.InputTokenCount);
        Assert.Equal(5, usage.Details.OutputTokenCount);
        Assert.Equal(15, usage.Details.TotalTokenCount);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_AccumulatesToolUseDeltasIntoFunctionCall()
    {
        var stream = new ConverseStreamOutput(
            new MemoryStream(new byte[] { 0 }),
            new FakeEventStreamDecoder(
            [
                Message("contentBlockStart", """{"contentBlockIndex":0,"start":{"type":"toolUse","toolUse":{"toolUseId":"tool_1","name":"get_weather","input":{}}}}"""),
                Message("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"type":"toolUse","toolUse":{"input":"{\"city\""}}}"""),
                Message("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"type":"toolUse","toolUse":{"input":": \"Paris\"}"}}}"""),
                Message("messageStop", """{"stopReason":"tool_use"}"""),
                Message("metadata", """{"usage":{"inputTokens":10,"outputTokens":5,"totalTokens":15}}""")
            ]));
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseStreamResponse
            {
                Stream = stream,
                ResponseMetadata = new ResponseMetadata { RequestId = "req-1" }
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        var updates = await CollectStreamingUpdates(chat, TestContext.Current.CancellationToken);

        var stop = updates.First(u => u.FinishReason != null);
        Assert.Equal(ChatFinishReason.ToolCalls, stop.FinishReason);

        var toolCall = updates
            .SelectMany(u => u.Contents.OfType<FunctionCallContent>())
            .Single();
        Assert.Equal("tool_1", toolCall.CallId);
        Assert.Equal("get_weather", toolCall.Name);
        Assert.Equal("Paris", ((JsonElement)toolCall.Arguments!["city"]!).GetString());
    }

    [Fact]
    public async Task GetStreamingResponseAsync_MapsReasoningContentDeltasToTextReasoningContent()
    {
        var stream = new ConverseStreamOutput(
            new MemoryStream(new byte[] { 0 }),
            new FakeEventStreamDecoder(
            [
                Message("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"reasoningContent":{"text":"Weighing the "}}}"""),
                Message("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"reasoningContent":{"text":"options."}}}"""),
                Message("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"reasoningContent":{"signature":"sig-abc"}}}"""),
                Message("contentBlockDelta", """{"contentBlockIndex":1,"delta":{"text":"The answer."}}"""),
                Message("messageStop", """{"stopReason":"end_turn"}""")
            ]));
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseStreamResponse
            {
                Stream = stream,
                ResponseMetadata = new ResponseMetadata { RequestId = "req-1" }
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "anthropic.claude-3-7-sonnet-20250219-v1:0"
        }, runtimeClient: runtime.Object);

        var updates = await CollectStreamingUpdates(chat, TestContext.Current.CancellationToken);

        var reasoningChunks = updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).ToList();
        Assert.Equal("Weighing the options.", string.Concat(reasoningChunks.Select(r => r.Text)));
        var sealedBlock = Assert.Single(BedrockReasoningEnvelope.Unpack(string.Concat(reasoningChunks.Select(r => r.ProtectedData))));
        Assert.Equal("Weighing the options.", sealedBlock.Text);
        Assert.Equal("sig-abc", sealedBlock.Signature);

        var answerText = string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal("The answer.", answerText);
    }

    [Fact]
    public async Task GetResponseAsync_WhenReasoningIsRequested_SendsThinkingInAdditionalModelRequestFields()
    {
        ConverseRequest? captured = null;
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConverseRequest request, CancellationToken ct) =>
            {
                captured = request;
                return OkResponse();
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "anthropic.claude-3-7-sonnet-20250219-v1:0"
        }, runtimeClient: runtime.Object);

        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = Microsoft.Extensions.AI.ReasoningEffort.High } },
            cancellationToken: TestContext.Current.CancellationToken);

        var thinking = captured!.AdditionalModelRequestFields.AsDictionary()["thinking"].AsDictionary();
        Assert.Equal("enabled", thinking["type"].AsString());
        Assert.Equal(16384, thinking["budget_tokens"].AsInt());
    }

    [Fact]
    public async Task GetResponseAsync_RoundTripsAPriorTextReasoningContentBackAsAReasoningContentBlock()
    {
        ConverseRequest? captured = null;
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConverseRequest request, CancellationToken ct) =>
            {
                captured = request;
                return OkResponse();
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "anthropic.claude-3-7-sonnet-20250219-v1:0"
        }, runtimeClient: runtime.Object);

        var priorAssistantMessage = new ChatMessage(ChatRole.Assistant, "");
        priorAssistantMessage.Contents.Add(new TextReasoningContent("Earlier thought.") { ProtectedData = "sig-xyz" });
        priorAssistantMessage.Contents.Add(new TextContent("Earlier answer."));

        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hello"), priorAssistantMessage],
            cancellationToken: TestContext.Current.CancellationToken);

        var assistantTurn = captured!.Messages.Single(m => m.Role == ConversationRole.Assistant);
        var reasoningBlock = assistantTurn.Content.Single(c => c.ReasoningContent != null).ReasoningContent;
        Assert.Equal("Earlier thought.", reasoningBlock.ReasoningText.Text);
        Assert.Equal("sig-xyz", reasoningBlock.ReasoningText.Signature);
        Assert.Contains(assistantTurn.Content, c => c.Text == "Earlier answer.");
    }

    // ---- Error normalization ----

    [Theory]
    [InlineData(typeof(ThrottlingException), LariErrorCategory.RateLimited)]
    [InlineData(typeof(ServiceQuotaExceededException), LariErrorCategory.RateLimited)]
    [InlineData(typeof(AccessDeniedException), LariErrorCategory.Unauthorized)]
    [InlineData(typeof(ModelNotReadyException), LariErrorCategory.ModelUnavailable)]
    [InlineData(typeof(ModelTimeoutException), LariErrorCategory.ModelUnavailable)]
    [InlineData(typeof(ResourceNotFoundException), LariErrorCategory.InvalidRequest)]
    [InlineData(typeof(InternalServerException), LariErrorCategory.ProviderError)]
    public async Task GetResponseAsync_ClassifiesAwsServiceErrors(Type exceptionType, LariErrorCategory expected)
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync((AmazonServiceException)Activator.CreateInstance(exceptionType, "boom")!);

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(expected, exception.Category);
    }

    [Fact]
    public async Task GetResponseAsync_ValidationExceptionWithTokenLimit_MapsToContextLimitExceeded()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ValidationException("Input token limit exceeded"));

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ContextLimitExceeded, exception.Category);
    }

    [Theory]
    [InlineData("Input is too long for requested model.", LariErrorCategory.ContextLimitExceeded)]
    [InlineData("The model returned the following errors: prompt is too long: 208310 tokens > 200000 maximum", LariErrorCategory.ContextLimitExceeded)]
    [InlineData("The model returned the following errors: input length and `max_tokens` exceed context limit: 188240 + 21333 > 204798", LariErrorCategory.ContextLimitExceeded)]
    [InlineData("Input Tokens Exceeded: Number of input tokens exceeds maximum length. Please update the input to try again.", LariErrorCategory.ContextLimitExceeded)]
    [InlineData("The model returned the following errors: This model's maximum context length is 131072 tokens.", LariErrorCategory.ContextLimitExceeded)]
    [InlineData("Too many input tokens. Max input tokens: 8192, request input token count: 9875", LariErrorCategory.ContextLimitExceeded)]
    [InlineData("The maximum tokens you requested exceeds the model limit of 4096.", LariErrorCategory.InvalidRequest)]
    [InlineData("Malformed input request: #/max_tokens: 100000 is not less or equal to 4096", LariErrorCategory.InvalidRequest)]
    public async Task GetResponseAsync_ValidationException_TellsOverflowFromOtherRefusals(string message, LariErrorCategory expected)
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ValidationException(message));

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.nova-micro-v1:0"
        }, runtimeClient: runtime.Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(expected, exception.Category);
    }

    [Fact]
    public async Task GetResponseAsync_GenericValidationException_MapsToInvalidRequest()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ValidationException("Unknown model"));

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.InvalidRequest, exception.Category);
    }

    [Fact]
    public async Task GetResponseAsync_ClientConnectivityFailure_MapsToModelUnavailable()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonClientException("Connection closed"));

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ModelUnavailable, exception.Category);
    }

    [Fact]
    public async Task GetResponseAsync_Cancellation_MapsToCancelled()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: cts.Token));

        Assert.Equal(LariErrorCategory.Cancelled, exception.Category);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_CancellationOnStart_MapsToCancelled()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            CollectStreamingUpdates(chat, cts.Token));

        Assert.Equal(LariErrorCategory.Cancelled, exception.Category);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ServiceErrorOnStart_MapsToRateLimited()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ThrottlingException("slow down"));

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            CollectStreamingUpdates(chat, TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.RateLimited, exception.Category);
    }

    // ---- Model discovery ----

    [Fact]
    public async Task ListModelsAsync_ReturnsOnlyTextModels()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        var bedrock = new Mock<AmazonBedrockClient>(RegionEndpoint.USEast1);
        bedrock
            .Setup(c => c.ListFoundationModelsAsync(
                It.IsAny<global::Amazon.Bedrock.Model.ListFoundationModelsRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new global::Amazon.Bedrock.Model.ListFoundationModelsResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                ModelSummaries =
                [
                    new global::Amazon.Bedrock.Model.FoundationModelSummary
                    {
                        ModelId = "amazon.titan-text-express-v1",
                        ModelName = "Titan Text Express",
                        OutputModalities = new List<string> { "TEXT" }
                    },
                    new global::Amazon.Bedrock.Model.FoundationModelSummary
                    {
                        ModelId = "amazon.titan-embed-text-v1",
                        ModelName = "Titan Embed Text",
                        OutputModalities = new List<string> { "EMBEDDING" }
                    }
                ]
            });

        var chat = new BedrockChatClient(new BedrockOptions
        {
            Region = "us-east-1",
            ModelId = "amazon.titan-text-express-v1"
        }, runtimeClient: runtime.Object, bedrockClient: bedrock.Object);

        var models = await chat.ListModelsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var model = Assert.Single(models);
        Assert.Equal("amazon.titan-text-express-v1", model.Id);
        Assert.Equal("Titan Text Express", model.Name);
    }

    // ---- Helpers ----

    private static async Task<List<ChatResponseUpdate>> CollectStreamingUpdates(
        BedrockChatClient chat,
        CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chat.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: cancellationToken))
        {
            updates.Add(update);
        }
        return updates;
    }

    private static ConverseResponse OkResponse() => new()
    {
        Output = new ConverseOutput
        {
            Message = new Message
            {
                Role = ConversationRole.Assistant,
                Content = [new ContentBlock { Text = "ok" }]
            }
        },
        StopReason = new StopReason("end_turn"),
        ResponseMetadata = new ResponseMetadata { RequestId = "req-1" }
    };

    private static EventStreamMessage Message(string eventType, string json)
    {
        var messageType = new EventStreamHeader(":message-type");
        messageType.SetString("event");
        var eventTypeHeader = new EventStreamHeader(":event-type");
        eventTypeHeader.SetString(eventType);
        return new EventStreamMessage(
            new List<IEventStreamHeader> { messageType, eventTypeHeader },
            Encoding.UTF8.GetBytes(json));
    }

    private static AIFunction WeatherFunction() => new StaticSchemaFunction(
        "get_weather",
        "Get the weather for a city.",
        JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "city": { "type": "string" }
          },
          "required": ["city"]
        }
        """).RootElement);

    private sealed class FakeEventStreamDecoder : IEventStreamDecoder
    {
        private readonly Queue<EventStreamMessage> _messages;

        public FakeEventStreamDecoder(IEnumerable<EventStreamMessage> messages) =>
            _messages = new Queue<EventStreamMessage>(messages);

        public event EventHandler<EventStreamMessageReceivedEventArgs>? MessageReceived;

        public void ProcessData(byte[] data, int offset, int count)
        {
            while (_messages.Count > 0)
            {
                MessageReceived?.Invoke(
                    this,
                    new EventStreamMessageReceivedEventArgs(_messages.Dequeue()));
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class StaticSchemaFunction : AIFunction
    {
        private readonly JsonElement _schema;

        public StaticSchemaFunction(string name, string description, JsonElement schema)
        {
            Name = name;
            Description = description;
            _schema = schema;
        }

        public override string Name { get; }

        public override string Description { get; }

        public override JsonElement JsonSchema => _schema;

        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>("ok");
    }
}
