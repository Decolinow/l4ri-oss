using System.Text.Json;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Chat;

/// <summary>A JSON Schema response format becomes the Converse output config.</summary>
public sealed class BedrockStructuredOutputTests
{
    private const string Schema = """{"type":"object","properties":{"label":{"type":"string"}},"required":["label"],"additionalProperties":false}""";

    [Fact]
    public async Task ASchemaIsSentAsAJsonSchemaTextFormat()
    {
        var request = await CaptureAsync(new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(Schema).RootElement.Clone(), "classification", "Spam or not")
        });

        var format = request.OutputConfig.TextFormat;
        Assert.Equal(OutputFormatType.Json_schema, format.Type);
        var definition = format.Structure.JsonSchema;
        Assert.Equal("classification", definition.Name);
        Assert.Equal("Spam or not", definition.Description);
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(Schema).RootElement, JsonDocument.Parse(definition.Schema).RootElement));
    }

    [Fact]
    public async Task WithoutAResponseFormatThereIsNoOutputConfig()
    {
        var plain = await CaptureAsync(new ChatOptions { Temperature = 0.3f });
        var text = await CaptureAsync(new ChatOptions { ResponseFormat = ChatResponseFormat.Text });

        Assert.Null(plain.OutputConfig);
        Assert.Null(text.OutputConfig);
    }

    [Fact]
    public async Task TheStreamingRequestCarriesTheSameOutputConfig()
    {
        // The runtime only streams, and Bedrock builds the stream request in its own overload.
        ConverseStreamRequest? captured = null;
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .Callback((ConverseStreamRequest request, CancellationToken _) => captured = request)
            .ThrowsAsync(new InvalidOperationException("stop after capture"));
        var chat = new BedrockChatClient(
            new BedrockOptions { Region = "us-east-1", ModelId = "amazon.titan-text-express-v1" },
            runtimeClient: runtime.Object);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in chat.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Hello")],
                new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(Schema).RootElement.Clone(), "classification") },
                TestContext.Current.CancellationToken))
            {
            }
        });

        var definition = captured!.OutputConfig.TextFormat.Structure.JsonSchema;
        Assert.Equal("classification", definition.Name);
        Assert.Equal(OutputFormatType.Json_schema, captured.OutputConfig.TextFormat.Type);
    }

    [Fact]
    public async Task PlainJsonIsRefusedBeforeSending_NamingTheProvider()
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        var chat = new BedrockChatClient(
            new BedrockOptions { Region = "us-east-1", ModelId = "amazon.titan-text-express-v1" },
            runtimeClient: runtime.Object);

        var error = await Assert.ThrowsAsync<LariException>(() => chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            new ChatOptions { ResponseFormat = ChatResponseFormat.Json },
            TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Equal(StructuredOutputErrors.UnsupportedCode, error.Data[StructuredOutputErrors.DataKey]);
        Assert.Contains("bedrock", error.Message, StringComparison.OrdinalIgnoreCase);
        runtime.Verify(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<ConverseRequest> CaptureAsync(ChatOptions options)
    {
        ConverseRequest? captured = null;
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime
            .Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConverseRequest request, CancellationToken _) =>
            {
                captured = request;
                return new ConverseResponse
                {
                    Output = new ConverseOutput
                    {
                        Message = new Message { Role = ConversationRole.Assistant, Content = [new ContentBlock { Text = "{}" }] }
                    },
                    StopReason = new StopReason("end_turn"),
                    ResponseMetadata = new ResponseMetadata { RequestId = "req-1" }
                };
            });
        var chat = new BedrockChatClient(
            new BedrockOptions { Region = "us-east-1", ModelId = "amazon.titan-text-express-v1" },
            runtimeClient: runtime.Object);

        await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Hello")], options, TestContext.Current.CancellationToken);
        return captured!;
    }
}
