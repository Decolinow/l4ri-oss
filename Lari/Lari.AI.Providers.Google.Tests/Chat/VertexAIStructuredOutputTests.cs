using System.Text.Json;
using Google.Cloud.AIPlatform.V1;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Providers.Google.Tests.Chat;

/// <summary>A JSON response format becomes controlled generation in the generation config.</summary>
public sealed class VertexAIStructuredOutputTests
{
    private const string Schema = """{"type":"object","properties":{"label":{"type":"string"}},"required":["label"],"additionalProperties":false}""";

    [Fact]
    public async Task ASchemaSetsTheJsonMimeTypeAndTheResponseJsonSchema()
    {
        var request = await CaptureAsync(new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(Schema).RootElement.Clone(), "classification")
        });

        Assert.Equal("application/json", request.GenerationConfig.ResponseMimeType);
        var sent = JsonDocument.Parse(global::Google.Protobuf.JsonFormatter.Default.Format(request.GenerationConfig.ResponseJsonSchema));
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(Schema).RootElement, sent.RootElement));
    }

    [Fact]
    public async Task PlainJsonSetsOnlyTheMimeType()
    {
        var request = await CaptureAsync(new ChatOptions { ResponseFormat = ChatResponseFormat.Json });

        Assert.Equal("application/json", request.GenerationConfig.ResponseMimeType);
        Assert.Null(request.GenerationConfig.ResponseJsonSchema);
    }

    [Fact]
    public async Task WithoutAResponseFormatTheGenerationConfigHasNeitherField()
    {
        var plain = await CaptureAsync(new ChatOptions { Temperature = 0.3f });
        var text = await CaptureAsync(new ChatOptions { ResponseFormat = ChatResponseFormat.Text, Temperature = 0.3f });

        Assert.All([plain, text], request =>
        {
            Assert.Equal(string.Empty, request.GenerationConfig.ResponseMimeType);
            Assert.Null(request.GenerationConfig.ResponseJsonSchema);
        });
    }

    private static async Task<GenerateContentRequest> CaptureAsync(ChatOptions options)
    {
        GenerateContentRequest? captured = null;
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GenerateContentRequest request, CancellationToken _) =>
            {
                captured = request;
                return new GenerateContentResponse
                {
                    Candidates =
                    {
                        new Candidate
                        {
                            Content = new Content { Parts = { new Part { Text = "{}" } } },
                            FinishReason = Candidate.Types.FinishReason.Stop
                        }
                    }
                };
            });
        var chat = new VertexAIChatClient(
            new VertexAIOptions { ProjectId = "project-1", Location = "us-central1", ModelId = "gemini-1.5-pro" },
            client: client.Object,
            modelClient: new Mock<ModelServiceClient>().Object);

        await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Hello")], options, TestContext.Current.CancellationToken);
        return captured!;
    }
}
