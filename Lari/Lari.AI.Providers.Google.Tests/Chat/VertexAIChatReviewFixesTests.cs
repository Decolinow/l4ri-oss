using Google.Api.Gax.Grpc;
using Google.Cloud.AIPlatform.V1;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;
using ProtobufValue = Google.Protobuf.WellKnownTypes.Value;

namespace Lari.AI.Providers.Google.Tests.Chat;

/// <summary>Regression tests of the review of <see cref="VertexAIChatClient"/> against the Gemini 3 checklist.</summary>
public sealed class VertexAIChatReviewFixesTests
{
    private static VertexAIChatClient Client(
        Mock<PredictionServiceClient>? prediction = null, VertexAIOptions? options = null)
        => new(options ?? new VertexAIOptions { ProjectId = "p", Location = "us-central1", ModelId = "gemini-3.5-flash-lite" },
            prediction?.Object ?? new Mock<PredictionServiceClient>().Object, new Mock<ModelServiceClient>().Object);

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

    private static GenerateContentResponse Answer(params Part[] parts) => new()
    {
        Candidates = { new Candidate { FinishReason = Candidate.Types.FinishReason.Stop, Content = new Content { Role = "model", Parts = { parts } } } }
    };

    private static Part Call(string name, string city, ByteString? signature = null)
    {
        var part = new Part { FunctionCall = new FunctionCall { Name = name, Args = new Struct { Fields = { ["city"] = ProtobufValue.ForString(city) } } } };
        if (signature is not null)
        {
            part.ThoughtSignature = signature;
        }

        return part;
    }

    [Fact]
    public async Task ANonStreamedThoughtPartIsReasoningNotAnswerText()
    {
        var client = Client(Returning(Answer(
            new Part { Text = "private reasoning", Thought = true, ThoughtSignature = ByteString.CopyFromUtf8("sig") },
            new Part { Text = "The answer." })));

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("The answer.", response.Text);
        var reasoning = response.Messages[0].Contents.OfType<TextReasoningContent>().Single();
        Assert.Equal("private reasoning", reasoning.Text);
        Assert.Equal(Convert.ToBase64String("sig"u8.ToArray()), reasoning.ProtectedData);
    }

    [Fact]
    public async Task ParallelCallsKeepTheirSignatureAndGetDistinctIdsAndShareOneAnswerTurn()
    {
        GenerateContentRequest? captured = null;
        var signature = ByteString.CopyFromUtf8("call-sig");
        var first = await Client(Returning(Answer(Call("weather", "Paris", signature), Call("weather", "Paris"))))
            .GetResponseAsync([new ChatMessage(ChatRole.User, "go")], cancellationToken: TestContext.Current.CancellationToken);
        var calls = first.Messages[0].Contents.OfType<FunctionCallContent>().ToList();
        Assert.Equal(2, calls.Count);
        Assert.NotEqual(calls[0].CallId, calls[1].CallId);

        var client = Client(Returning(Answer(new Part { Text = "done" }), r => captured = r));
        await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.User, "go"),
                first.Messages[0],
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent(calls[0].CallId, "sunny")]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent(calls[1].CallId, "sunny")])
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["user", "model", "user"], captured!.Contents.Select(c => c.Role));
        var modelParts = captured.Contents[1].Parts;
        Assert.Equal(2, modelParts.Count(p => p.FunctionCall != null));
        Assert.Equal(signature, modelParts.First(p => p.FunctionCall != null).ThoughtSignature);
        Assert.True(modelParts.Last(p => p.FunctionCall != null).ThoughtSignature.IsEmpty);
        Assert.Equal(2, captured.Contents[2].Parts.Count(p => p.FunctionResponse != null));
    }

    [Fact]
    public async Task ACallSignatureSurvivesTheRuntimeConcatenatingStreamedBlobs()
    {
        GenerateContentRequest? captured = null;
        var responses = new[]
        {
            new GenerateContentResponse { Candidates = { new Candidate { Content = new Content { Parts = { new Part { Text = "plan", Thought = true, ThoughtSignature = ByteString.CopyFromUtf8("thought-sig") } } } } } },
            Answer(Call("weather", "Rome", ByteString.CopyFromUtf8("call-sig")))
        };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in Client().GetStreamingResponseAsync(ToAsync(responses), TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var call = updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).Single();
        var blobs = string.Concat(updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Select(r => r.ProtectedData));
        var assistant = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("plan") { ProtectedData = blobs }, call]);
        await Client(Returning(Answer(new Part { Text = "ok" }), r => captured = r)).GetResponseAsync(
            [new ChatMessage(ChatRole.User, "go"), assistant, new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "x")])],
            cancellationToken: TestContext.Current.CancellationToken);

        var parts = captured!.Contents[1].Parts;
        Assert.Equal(ByteString.CopyFromUtf8("thought-sig"), parts.Single(p => p.Thought).ThoughtSignature);
        Assert.Equal(ByteString.CopyFromUtf8("call-sig"), parts.Single(p => p.FunctionCall != null).ThoughtSignature);
    }

    [Fact]
    public async Task CallSignaturesAreIndexedAcrossTheChunksOfOneStreamedAnswer()
    {
        var responses = new[]
        {
            Answer(Call("weather", "Paris", ByteString.CopyFromUtf8("sig-0"))),
            Answer(Call("weather", "Rome", ByteString.CopyFromUtf8("sig-1")))
        };
        var blobs = new List<string>();
        await foreach (var update in Client().GetStreamingResponseAsync(ToAsync(responses), TestContext.Current.CancellationToken))
        {
            blobs.AddRange(update.Contents.OfType<TextReasoningContent>().Select(r => r.ProtectedData!));
        }

        Assert.Equal(2, blobs.Count);
        Assert.Equal([0], VertexAIChatClient.CallSignature.Unpack(blobs[0]).Select(s => s.Index));
        Assert.Equal([1], VertexAIChatClient.CallSignature.Unpack(blobs[1]).Select(s => s.Index));
    }

    [Fact]
    public async Task UsageCarriesThinkingTokensAsReasoningAndOutputAndKeepsCachedSeparate()
    {
        var response = Answer(new Part { Text = "x" });
        response.UsageMetadata = new GenerateContentResponse.Types.UsageMetadata
        {
            PromptTokenCount = 100, CachedContentTokenCount = 40, CandidatesTokenCount = 20, ThoughtsTokenCount = 15, TotalTokenCount = 135
        };

        var result = await Client(Returning(response)).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(60, result.Usage!.InputTokenCount);
        Assert.Equal(40, result.Usage.CachedInputTokenCount);
        Assert.Equal(35, result.Usage.OutputTokenCount);
        Assert.Equal(15, result.Usage.ReasoningTokenCount);
    }

    [Fact]
    public async Task ABlockedPromptIsAContentFilterFinishAndAMalformedCallIsNotAToolCall()
    {
        var blocked = new GenerateContentResponse
        {
            PromptFeedback = new GenerateContentResponse.Types.PromptFeedback { BlockReason = GenerateContentResponse.Types.PromptFeedback.Types.BlockedReason.Safety }
        };
        var malformed = Answer(new Part { Text = "x" });
        malformed.Candidates[0].FinishReason = Candidate.Types.FinishReason.MalformedFunctionCall;

        var first = await Client(Returning(blocked)).GetResponseAsync([new ChatMessage(ChatRole.User, "x")], cancellationToken: TestContext.Current.CancellationToken);
        var second = await Client(Returning(malformed)).GetResponseAsync([new ChatMessage(ChatRole.User, "x")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ChatFinishReason.ContentFilter, first.FinishReason);
        Assert.NotEqual(ChatFinishReason.ToolCalls, second.FinishReason);
        Assert.Equal("malformed_function_call", second.FinishReason!.Value.Value);
    }

    [Fact]
    public async Task ImagesAudioAndPdfsAreSentAsInlineData()
    {
        GenerateContentRequest? captured = null;
        var message = new ChatMessage(ChatRole.User, [new TextContent("see"), new DataContent(new byte[] { 1, 2 }, "image/png"), new DataContent(new byte[] { 3 }, "application/pdf")]);

        await Client(Returning(Answer(new Part { Text = "ok" }), r => captured = r))
            .GetResponseAsync([message], cancellationToken: TestContext.Current.CancellationToken);

        var parts = captured!.Contents[0].Parts;
        Assert.Equal("image/png", parts[1].InlineData.MimeType);
        Assert.Equal("application/pdf", parts[2].InlineData.MimeType);
    }

    [Fact]
    public void TheClientReportsItsProviderNameForBillingAndTheDefaultModelIsCurrent()
    {
        var client = Client();

        var metadata = (ChatClientMetadata)client.GetService(typeof(ChatClientMetadata))!;

        Assert.Equal("vertex-ai", metadata.ProviderName);
        Assert.Equal("gemini-3.5-flash-lite", new VertexAIOptions().ModelId);
        Assert.Equal("gemini-3.5-flash-lite", metadata.DefaultModelId);
    }

    private static async IAsyncEnumerable<GenerateContentResponse> ToAsync(IEnumerable<GenerateContentResponse> items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.Yield();
        }
    }
}
