using Google.Api.Gax.Grpc;
using Google.Cloud.AIPlatform.V1;
using Grpc.Core;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Providers.Google.Tests.Chat;

/// <summary>Stop reasons, unfinished streams, image links and the usage of a failed stream.</summary>
public sealed class VertexAIIncompleteAnswerTests
{
    private static VertexAIChatClient Client(Mock<PredictionServiceClient>? prediction = null)
        => new(new VertexAIOptions { ProjectId = "p", Location = "us-central1", ModelId = "gemini-3.5-flash-lite" },
            prediction?.Object ?? new Mock<PredictionServiceClient>().Object, new Mock<ModelServiceClient>().Object);

    private static GenerateContentResponse Chunk(Candidate.Types.FinishReason reason, int promptTokens = 0) => new()
    {
        Candidates = { new Candidate { FinishReason = reason, Content = new Content { Role = "model", Parts = { new Part { Text = "partial" } } } } },
        UsageMetadata = promptTokens > 0 ? new GenerateContentResponse.Types.UsageMetadata { PromptTokenCount = promptTokens } : null
    };

    [Theory]
    [InlineData(Candidate.Types.FinishReason.Other)]
    [InlineData((Candidate.Types.FinishReason)999)]
    public async Task AnyOtherStopReasonIsReportedAsItself(Candidate.Types.FinishReason reason)
    {
        var updates = new List<ChatResponseUpdate>();

        await Collect(Client(), updates, Stream(Chunk(reason)));

        var finish = Assert.Single(updates, u => u.FinishReason is not null).FinishReason!.Value;
        Assert.NotEqual(ChatFinishReason.Stop, finish);
    }

    [Fact]
    public async Task AStreamThatEndsWithoutAStopReasonIsAFailure()
    {
        var failure = await Assert.ThrowsAsync<LariException>(() => Collect(Client(), [], Stream(Chunk(Candidate.Types.FinishReason.Unspecified))));

        Assert.Equal(LariErrorCategory.ProviderError, failure.Category);
    }

    [Fact]
    public async Task AFailedStreamStillReportsTheUsageItWasTold()
    {
        var updates = new List<ChatResponseUpdate>();

        await Assert.ThrowsAsync<LariException>(() => Collect(Client(), updates, Failing(Chunk(Candidate.Types.FinishReason.Unspecified, promptTokens: 7))));

        var usage = Assert.Single(updates.SelectMany(u => u.Contents.OfType<UsageContent>()));
        Assert.Equal(7, usage.Details.InputTokenCount);
    }

    [Fact]
    public async Task AnImageLinkIsSentToTheModel()
    {
        GenerateContentRequest? captured = null;
        var prediction = new Mock<PredictionServiceClient>();
        prediction.Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GenerateContentRequest request, CancellationToken _) =>
            {
                captured = request;
                return Chunk(Candidate.Types.FinishReason.Stop);
            });

        await Client(prediction).GetResponseAsync(
            [new ChatMessage(ChatRole.User, [new UriContent("gs://bucket/a.png", "image/png")])],
            cancellationToken: TestContext.Current.CancellationToken);

        var part = Assert.Single(Assert.Single(captured!.Contents).Parts);
        Assert.Equal("gs://bucket/a.png", part.FileData.FileUri);
        Assert.Equal("image/png", part.FileData.MimeType);
    }

    private static async Task Collect(VertexAIChatClient client, List<ChatResponseUpdate> updates, IAsyncEnumerable<GenerateContentResponse> responses)
    {
        await foreach (var update in client.GetStreamingResponseAsync(responses, TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }
    }

    private static async IAsyncEnumerable<GenerateContentResponse> Stream(params GenerateContentResponse[] chunks)
    {
        foreach (var chunk in chunks)
        {
            await Task.Yield();
            yield return chunk;
        }
    }

    private static async IAsyncEnumerable<GenerateContentResponse> Failing(GenerateContentResponse chunk)
    {
        await Task.Yield();
        yield return chunk;
        throw new RpcException(new Status(StatusCode.Unavailable, "gone"));
    }
}
