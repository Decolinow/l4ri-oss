using Google.Api.Gax;
using Google.Api.Gax.Grpc;
using Google.Cloud.AIPlatform.V1;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.AI;
using Moq;
using System.Text.Json;
using Xunit;
using ProtobufValue = Google.Protobuf.WellKnownTypes.Value;

namespace Lari.AI.Providers.Google.Tests.Chat;

/// <summary>
/// Contract tests for <see cref="VertexAIChatClient"/>:
/// request building (system instruction, generation config, tools, safety settings),
/// response mapping, streaming via the internal overload that accepts an
/// <see cref="IAsyncEnumerable{T}"/> of <see cref="GenerateContentResponse"/>,
/// and gRPC error normalization. No network.
/// </summary>
public sealed class VertexAIChatClientTests
{
    // ---- Request building ----

    [Fact]
    public async Task GetResponseAsync_BuildsRequestWithSystemInstructionGenerationConfigToolsAndSafety()
    {
        GenerateContentRequest? captured = null;
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GenerateContentRequest request, CancellationToken ct) =>
            {
                captured = request;
                return OkResponse();
            });

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        await chat.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, "You are a helpful assistant."),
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
        Assert.Equal(
            "projects/project-1/locations/us-central1/publishers/google/models/gemini-1.5-pro",
            captured!.Model);

        // System instruction is set, not a message turn.
        Assert.NotNull(captured.SystemInstruction);
        Assert.Equal("user", captured.SystemInstruction.Role);
        Assert.Equal("You are a helpful assistant.", captured.SystemInstruction.Parts[0].Text);

        // User and tool messages are in Contents; tool results go to "user" role, and consecutive turns of one role are one turn.
        Assert.Single(captured.Contents);
        Assert.Equal("user", captured.Contents[0].Role);
        Assert.Equal("Hello", captured.Contents[0].Parts[0].Text);
        Assert.NotNull(captured.Contents[0].Parts[1].FunctionResponse);

        // Generation config.
        Assert.NotNull(captured.GenerationConfig);
        Assert.Equal(0.4f, captured.GenerationConfig.Temperature);
        Assert.Equal(0.9f, captured.GenerationConfig.TopP);
        Assert.Equal(40, captured.GenerationConfig.TopK);
        Assert.Equal(512, captured.GenerationConfig.MaxOutputTokens);
        Assert.Equal(new[] { "STOP" }, captured.GenerationConfig.StopSequences);

        // Tools.
        var tool = Assert.Single(captured.Tools);
        var func = Assert.Single(tool.FunctionDeclarations);
        Assert.Equal("get_weather", func.Name);
        Assert.NotNull(func.ParametersJsonSchema);

        // Tool config (function calling config).
        Assert.NotNull(captured.ToolConfig);
        Assert.Equal(FunctionCallingConfig.Types.Mode.Any, captured.ToolConfig.FunctionCallingConfig.Mode);
        Assert.Equal("get_weather", Assert.Single(captured.ToolConfig.FunctionCallingConfig.AllowedFunctionNames));
    }

    [Fact]
    public async Task GetResponseAsync_RoundTripsAPriorTextReasoningContentBackAsAThoughtPart()
    {
        GenerateContentRequest? captured = null;
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GenerateContentRequest request, CancellationToken ct) =>
            {
                captured = request;
                return OkResponse();
            });

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        var priorAssistantMessage = new ChatMessage(ChatRole.Assistant, "");
        priorAssistantMessage.Contents.Add(new TextReasoningContent("Earlier thought.") { ProtectedData = Convert.ToBase64String("sig"u8.ToArray()) });
        priorAssistantMessage.Contents.Add(new TextContent("Earlier answer."));

        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hello"), priorAssistantMessage],
            cancellationToken: TestContext.Current.CancellationToken);

        var modelTurn = captured!.Contents.Single(c => c.Role == "model");
        var thoughtPart = modelTurn.Parts.Single(p => p.Thought);
        Assert.Equal("Earlier thought.", thoughtPart.Text);
        Assert.Equal(Convert.ToBase64String("sig"u8.ToArray()), Convert.ToBase64String(thoughtPart.ThoughtSignature.ToByteArray()));
        Assert.Contains(modelTurn.Parts, p => !p.Thought && p.Text == "Earlier answer.");
    }

    [Fact]
    public async Task GetResponseAsync_UsesModelIdFromChatOptionsWhenProvided()
    {
        GenerateContentRequest? captured = null;
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GenerateContentRequest request, CancellationToken ct) =>
            {
                captured = request;
                return OkResponse();
            });

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            new ChatOptions { ModelId = "gemini-2.0-flash" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("gemini-2.0-flash", captured!.Model);
    }

    [Fact]
    public async Task GetResponseAsync_AppliesSafetySettings()
    {
        GenerateContentRequest? captured = null;
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GenerateContentRequest request, CancellationToken ct) =>
            {
                captured = request;
                return OkResponse();
            });

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro",
            SafetySettings =
            [
                new SafetySettingDescriptor { Category = "DangerousContent", Threshold = "BlockOnlyHigh" }
            ]
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken);

        var setting = Assert.Single(captured!.SafetySettings);
        Assert.Equal(HarmCategory.DangerousContent, setting.Category);
        Assert.Equal(SafetySetting.Types.HarmBlockThreshold.BlockOnlyHigh, setting.Threshold);
    }

    // ---- Response mapping ----

    [Fact]
    public async Task GetResponseAsync_MapsTextToolUseUsageAndResponseId()
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GenerateContentResponse
            {
                ResponseId = "resp-1",
                ModelVersion = "gemini-1.5-pro",
                Candidates =
                {
                    new Candidate
                    {
                        Content = new Content
                        {
                            Parts =
                            {
                                new Part { Text = "Looking up the weather." },
                                new Part
                                {
                                    FunctionCall = new FunctionCall
                                    {
                                        Name = "get_weather",
                                        Args = new Struct
                                        {
                                            Fields = { ["city"] = ProtobufValue.ForString("Paris") }
                                        }
                                    }
                                }
                            }
                        },
                        FinishReason = Candidate.Types.FinishReason.Stop
                    }
                },
                UsageMetadata = new GenerateContentResponse.Types.UsageMetadata
                {
                    PromptTokenCount = 10,
                    CandidatesTokenCount = 5,
                    TotalTokenCount = 15
                }
            });

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        var response = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "What's the weather in Paris?")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Looking up the weather.", response.Text);
        Assert.Equal("gemini-1.5-pro", response.ModelId);
        Assert.Equal("resp-1", response.ResponseId);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);

        var toolCall = Assert.Single(response.Messages.First().Contents.OfType<FunctionCallContent>());
        Assert.Equal("get_weather", toolCall.Name);
        Assert.Equal("Paris", toolCall.Arguments!["city"]);

        Assert.Equal(10, response.Usage?.InputTokenCount);
        Assert.Equal(5, response.Usage?.OutputTokenCount);
        Assert.Equal(15, response.Usage?.TotalTokenCount);
    }

    [Fact]
    public async Task GetResponseAsync_WhenNoCandidates_ReturnsEmptyAssistantMessage()
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GenerateContentResponse
            {
                ResponseId = "resp-1",
                ModelVersion = "gemini-1.5-pro"
            });

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        var response = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Oi")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(string.Empty, response.Text);
        Assert.Null(response.FinishReason);
        Assert.Equal("resp-1", response.ResponseId);
    }

    // ---- Streaming ----

    [Fact]
    public async Task GetResponseAsync_ReportsUncachedInputTokensWhenPromptIncludesCachedContent()
    {
        // Gemini's promptTokenCount includes cachedContentTokenCount. InputTokenCount must be the
        // uncached remainder, otherwise the cost calculator bills cached tokens twice.
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GenerateContentResponse
            {
                Candidates =
                {
                    new Candidate
                    {
                        Content = new Content { Parts = { new Part { Text = "Cached answer." } } },
                        FinishReason = Candidate.Types.FinishReason.Stop
                    }
                },
                UsageMetadata = new GenerateContentResponse.Types.UsageMetadata
                {
                    PromptTokenCount = 100,
                    CachedContentTokenCount = 80,
                    CandidatesTokenCount = 5,
                    TotalTokenCount = 105
                }
            });

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        var response = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(20, response.Usage?.InputTokenCount);
        Assert.Equal(80, response.Usage?.CachedInputTokenCount);
        Assert.Equal(5, response.Usage?.OutputTokenCount);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_EmitsTextUpdatesFinishReasonAndFinalUsage()
    {
        var responses = new List<GenerateContentResponse>
        {
            new()
            {
                ResponseId = "resp-1",
                ModelVersion = "gemini-1.5-pro",
                Candidates = { new Candidate { Content = new Content { Parts = { new Part { Text = "Ol" } } } } }
            },
            new()
            {
                ResponseId = "resp-1",
                ModelVersion = "gemini-1.5-pro",
                Candidates = { new Candidate { Content = new Content { Parts = { new Part { Text = "á" } } } } }
            },
            new()
            {
                ResponseId = "resp-1",
                ModelVersion = "gemini-1.5-pro",
                Candidates = { new Candidate { Content = new Content(), FinishReason = Candidate.Types.FinishReason.Stop } }
            },
            new()
            {
                ResponseId = "resp-1",
                ModelVersion = "gemini-1.5-pro",
                UsageMetadata = new GenerateContentResponse.Types.UsageMetadata
                {
                    PromptTokenCount = 10,
                    CandidatesTokenCount = 5,
                    TotalTokenCount = 15
                }
            }
        };

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: new Mock<PredictionServiceClient>().Object, modelClient: new Mock<ModelServiceClient>().Object);

        var updates = await CollectStreamingUpdates(chat, ToAsyncEnumerable(responses), TestContext.Current.CancellationToken);

        var text = string.Concat(
            updates.SelectMany(u => u.Contents.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal("Olá", text);

        var stop = updates.First(u => u.FinishReason != null);
        Assert.Equal(ChatFinishReason.Stop, stop.FinishReason);
        Assert.Equal("resp-1", stop.ResponseId);

        var usage = updates.SelectMany(u => u.Contents.OfType<UsageContent>()).Single();
        Assert.Equal(10, usage.Details.InputTokenCount);
        Assert.Equal(5, usage.Details.OutputTokenCount);
        Assert.Equal(15, usage.Details.TotalTokenCount);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_MapsThoughtPartsToTextReasoningContentSeparateFromTheAnswer()
    {
        var responses = new List<GenerateContentResponse>
        {
            new()
            {
                ResponseId = "resp-1",
                ModelVersion = "gemini-1.5-pro",
                Candidates =
                {
                    new Candidate
                    {
                        Content = new Content
                        {
                            Parts =
                            {
                                new Part { Text = "Weighing the options...", Thought = true, ThoughtSignature = global::Google.Protobuf.ByteString.CopyFromUtf8("sig-bytes") }
                            }
                        }
                    }
                }
            },
            new()
            {
                ResponseId = "resp-1",
                ModelVersion = "gemini-1.5-pro",
                Candidates = { new Candidate { FinishReason = Candidate.Types.FinishReason.Stop, Content = new Content { Parts = { new Part { Text = "The answer." } } } } }
            }
        };

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: new Mock<PredictionServiceClient>().Object, modelClient: new Mock<ModelServiceClient>().Object);

        var updates = await CollectStreamingUpdates(chat, ToAsyncEnumerable(responses), TestContext.Current.CancellationToken);

        var reasoning = updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Single();
        Assert.Equal("Weighing the options...", reasoning.Text);
        Assert.Equal(Convert.ToBase64String("sig-bytes"u8.ToArray()), reasoning.ProtectedData);

        // The thought part must not also surface as answer text.
        var answerText = string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal("The answer.", answerText);
    }

    [Fact]
    public async Task GetResponseAsync_WhenReasoningIsRequested_SetsThinkingConfig()
    {
        GenerateContentRequest? captured = null;
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GenerateContentRequest request, CancellationToken ct) =>
            {
                captured = request;
                return OkResponse();
            });

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High, Output = ReasoningOutput.Full } },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(captured!.GenerationConfig.ThinkingConfig);
        Assert.True(captured.GenerationConfig.ThinkingConfig.IncludeThoughts);
        Assert.Equal(GenerationConfig.Types.ThinkingConfig.Types.ThinkingLevel.High, captured.GenerationConfig.ThinkingConfig.ThinkingLevel);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_AccumulatesFunctionCallParts()
    {
        var responses = new List<GenerateContentResponse>
        {
            new()
            {
                ResponseId = "resp-1",
                Candidates =
                {
                    new Candidate
                    {
                        Content = new Content
                        {
                            Parts =
                            {
                                new Part
                                {
                                    FunctionCall = new FunctionCall
                                    {
                                        Name = "get_weather",
                                        Args = new Struct { Fields = { ["city"] = ProtobufValue.ForString("Paris") } }
                                    }
                                }
                            }
                        },
                        FinishReason = Candidate.Types.FinishReason.Stop
                    }
                }
            }
        };

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: new Mock<PredictionServiceClient>().Object, modelClient: new Mock<ModelServiceClient>().Object);

        var updates = await CollectStreamingUpdates(chat, ToAsyncEnumerable(responses), TestContext.Current.CancellationToken);

        var toolCall = updates
            .SelectMany(u => u.Contents.OfType<FunctionCallContent>())
            .Single();
        Assert.Equal("get_weather", toolCall.Name);
        Assert.Equal("Paris", toolCall.Arguments!["city"]);
    }

    // ---- Error normalization ----

    [Theory]
    [InlineData(StatusCode.Cancelled, LariErrorCategory.Cancelled)]
    [InlineData(StatusCode.Unauthenticated, LariErrorCategory.Unauthorized)]
    [InlineData(StatusCode.PermissionDenied, LariErrorCategory.Unauthorized)]
    [InlineData(StatusCode.InvalidArgument, LariErrorCategory.InvalidRequest)]
    [InlineData(StatusCode.NotFound, LariErrorCategory.InvalidRequest)]
    [InlineData(StatusCode.ResourceExhausted, LariErrorCategory.RateLimited)]
    [InlineData(StatusCode.DeadlineExceeded, LariErrorCategory.ModelUnavailable)]
    [InlineData(StatusCode.Unavailable, LariErrorCategory.ModelUnavailable)]
    [InlineData(StatusCode.Internal, LariErrorCategory.ProviderError)]
    public async Task GetResponseAsync_ClassifiesRpcErrors(StatusCode statusCode, LariErrorCategory expected)
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RpcException(new Status(statusCode, "boom")));

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(expected, exception.Category);
    }

    [Fact]
    public async Task GetResponseAsync_InvalidArgumentWithTokenLimit_MapsToContextLimitExceeded()
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RpcException(new Status(StatusCode.InvalidArgument, "Input token limit exceeded")));

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ContextLimitExceeded, exception.Category);
    }

    [Theory]
    [InlineData("Unable to submit request because the input token count is 40000 but model only supports up to 32768.", LariErrorCategory.ContextLimitExceeded)]
    [InlineData("The input token count (1200000) exceeds the maximum number of tokens allowed (1048575).", LariErrorCategory.ContextLimitExceeded)]
    [InlineData("Unable to submit request because it has a maxOutputTokens value of 100000 but the supported range is from 1 (inclusive) to 65537 (exclusive).", LariErrorCategory.InvalidRequest)]
    [InlineData("Cached content is not supported in this context.", LariErrorCategory.InvalidRequest)]
    public async Task GetResponseAsync_InvalidArgument_TellsOverflowFromOtherRefusals(string detail, LariErrorCategory expected)
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RpcException(new Status(StatusCode.InvalidArgument, detail)));

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Oi")],
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(expected, exception.Category);
    }

    [Fact]
    public async Task GetResponseAsync_Cancellation_MapsToCancelled()
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: client.Object, modelClient: new Mock<ModelServiceClient>().Object);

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
        var responses = new ThrowingAsyncEnumerable<GenerateContentResponse>(new OperationCanceledException());

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: new Mock<PredictionServiceClient>().Object, modelClient: new Mock<ModelServiceClient>().Object);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            CollectStreamingUpdates(chat, responses, cts.Token));

        Assert.Equal(LariErrorCategory.Cancelled, exception.Category);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ServiceErrorOnStart_MapsToRateLimited()
    {
        var responses = new ThrowingAsyncEnumerable<GenerateContentResponse>(
            new RpcException(new Status(StatusCode.ResourceExhausted, "slow down")));

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: new Mock<PredictionServiceClient>().Object, modelClient: new Mock<ModelServiceClient>().Object);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            CollectStreamingUpdates(chat, responses, TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.RateLimited, exception.Category);
    }

    // ---- Model discovery ----

    [Fact]
    public async Task ListModelsAsync_ReturnsModelsFromModelService()
    {
        var modelClient = new Mock<ModelServiceClient>();
        var models = new[]
        {
            new Model { Name = "projects/p/locations/l/models/gemini-1.5-pro", DisplayName = "Gemini 1.5 Pro" },
            new Model { Name = "projects/p/locations/l/models/gemini-2.0-flash", DisplayName = "Gemini 2.0 Flash" }
        };
        var paged = new Mock<PagedAsyncEnumerable<ListModelsResponse, Model>>();
        paged.Setup(e => e.GetAsyncEnumerator(It.IsAny<CancellationToken>()))
            .Returns(new FakeAsyncEnumerator<Model>(models));
        modelClient
            .Setup(c => c.ListModelsAsync(It.IsAny<ListModelsRequest>(), It.IsAny<CallSettings>()))
            .Returns(paged.Object);

        var chat = new VertexAIChatClient(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            ModelId = "gemini-1.5-pro"
        }, client: new Mock<PredictionServiceClient>().Object, modelClient: modelClient.Object);

        var result = await chat.ListModelsAsync(cancellationToken: TestContext.Current.CancellationToken);

        // The project's own models come first, then the current publisher models the project listing can never return.
        Assert.Equal(2 + VertexAIChatClient.CurrentModels.Count, result.Count);
        Assert.Equal("gemini-1.5-pro", result[0].Id);
        Assert.Equal("Gemini 1.5 Pro", result[0].Name);
        Assert.Equal("gemini-2.0-flash", result[1].Id);
        Assert.Equal(VertexAIChatClient.CurrentModels, result.Skip(2).Select(m => m.Id));
    }

    // ---- Helpers ----

    private static async Task<List<ChatResponseUpdate>> CollectStreamingUpdates(
        VertexAIChatClient chat,
        IAsyncEnumerable<GenerateContentResponse> responses,
        CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chat.GetStreamingResponseAsync(responses, cancellationToken))
        {
            updates.Add(update);
        }
        return updates;
    }

    private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            yield return item;
        }
        await Task.CompletedTask;
    }

    private static GenerateContentResponse OkResponse() => new()
    {
        ResponseId = "resp-1",
        ModelVersion = "gemini-1.5-pro",
        Candidates =
        {
            new Candidate
            {
                Content = new Content { Parts = { new Part { Text = "ok" } } },
                FinishReason = Candidate.Types.FinishReason.Stop
            }
        }
    };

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

    private sealed class FakeAsyncEnumerator<T> : IAsyncEnumerator<T>
    {
        private readonly IEnumerator<T> _inner;

        public FakeAsyncEnumerator(IEnumerable<T> items) => _inner = items.GetEnumerator();

        public T Current => _inner.Current;

        public ValueTask<bool> MoveNextAsync() => new(_inner.MoveNext());

        public ValueTask DisposeAsync()
        {
            _inner.Dispose();
            return default;
        }
    }

    private sealed class ThrowingAsyncEnumerable<T> : IAsyncEnumerable<T>
    {
        private readonly Exception _exception;

        public ThrowingAsyncEnumerable(Exception exception) => _exception = exception;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => new ThrowingEnumerator(_exception);

        private sealed class ThrowingEnumerator : IAsyncEnumerator<T>
        {
            private readonly Exception _exception;

            public ThrowingEnumerator(Exception exception) => _exception = exception;

            public T Current => throw new InvalidOperationException();

            public ValueTask<bool> MoveNextAsync() => throw _exception;

            public ValueTask DisposeAsync() => default;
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
