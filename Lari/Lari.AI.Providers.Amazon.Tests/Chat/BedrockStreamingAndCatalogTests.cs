using Amazon;
using Amazon.Bedrock;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Amazon.Runtime.EventStreams;
using Amazon.Runtime.EventStreams.Internal;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Models;
using Microsoft.Extensions.AI;
using Moq;
using System.Text;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Chat;

/// <summary>Streamed reasoning blocks (signed, redacted, several per turn), cut-off tool calls and the model catalog.</summary>
public sealed class BedrockStreamingAndCatalogTests
{
    private static BedrockChatClient ClientFor(params EventStreamMessage[] messages)
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime.Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseStreamResponse
            {
                Stream = new ConverseStreamOutput(new MemoryStream(new byte[] { 0 }), new FakeDecoder(messages)),
                ResponseMetadata = new ResponseMetadata { RequestId = "req-1" }
            });
        return new BedrockChatClient(new BedrockOptions { Region = "us-east-1", ModelId = "us.anthropic.claude-sonnet-4-6" }, runtimeClient: runtime.Object);
    }

    private static async Task<List<ChatResponseUpdate>> CollectAsync(BedrockChatClient chat)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        return updates;
    }

    [Fact]
    public async Task Stream_TwoThinkingBlocksOfOneTurnStayTwoBlocksWhenTheRuntimeConcatenatesTheirProtectedData()
    {
        var chat = ClientFor(
            Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"reasoningContent":{"text":"one"}}}"""),
            Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"reasoningContent":{"signature":"sig-1"}}}"""),
            Event("contentBlockStop", """{"contentBlockIndex":0}"""),
            Event("contentBlockStart", """{"contentBlockIndex":1,"start":{"toolUse":{"toolUseId":"t1","name":"lookup"}}}"""),
            Event("contentBlockDelta", """{"contentBlockIndex":1,"delta":{"toolUse":{"input":"{\"q\":1}"}}}"""),
            Event("contentBlockStop", """{"contentBlockIndex":1}"""),
            Event("contentBlockDelta", """{"contentBlockIndex":2,"delta":{"reasoningContent":{"text":"two"}}}"""),
            Event("contentBlockDelta", """{"contentBlockIndex":2,"delta":{"reasoningContent":{"signature":"sig-2"}}}"""),
            Event("contentBlockStop", """{"contentBlockIndex":2}"""),
            Event("messageStop", """{"stopReason":"tool_use"}"""));

        var updates = await CollectAsync(chat);

        var protectedData = string.Concat(updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Select(r => r.ProtectedData));
        var blocks = BedrockReasoningEnvelope.Unpack(protectedData);
        Assert.Equal(["one", "two"], blocks.Select(b => b.Text));
        Assert.Equal(["sig-1", "sig-2"], blocks.Select(b => b.Signature));
        Assert.Single(updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()));
    }

    [Fact]
    public async Task Stream_ARedactedThinkingBlockIsKeptAsItsBytes()
    {
        var bytes = Convert.ToBase64String([1, 2, 3, 4]);
        var chat = ClientFor(
            Event("contentBlockDelta", "{\"contentBlockIndex\":0,\"delta\":{\"reasoningContent\":{\"redactedContent\":\"" + bytes + "\"}}}"),
            Event("contentBlockStop", """{"contentBlockIndex":0}"""),
            Event("messageStop", """{"stopReason":"end_turn"}"""));

        var updates = await CollectAsync(chat);

        var block = Assert.Single(BedrockReasoningEnvelope.Unpack(string.Concat(updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Select(r => r.ProtectedData))));
        Assert.Equal([1, 2, 3, 4], block.Redacted);
    }

    [Fact]
    public async Task Stream_ToolCallCutOffByTheOutputCeilingIsReportedNotRun()
    {
        var chat = ClientFor(
            Event("contentBlockStart", """{"contentBlockIndex":0,"start":{"toolUse":{"toolUseId":"t1","name":"write_file"}}}"""),
            Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"toolUse":{"input":"{\"path\":\"a.t"}}}"""),
            Event("messageStop", """{"stopReason":"max_tokens"}"""));

        var updates = await CollectAsync(chat);

        Assert.Empty(updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()));
        Assert.Contains(updates, u => u.AdditionalProperties?["lari.bedrock.truncated_tool_call"] as string == "write_file");
        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.Length);
    }

    [Fact]
    public async Task Stream_TheResolvedServiceTierRidesOnTheUsageUpdateSoTheCallIsBilledAtItsPrice()
    {
        var chat = ClientFor(
            Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"text":"hi"}}"""),
            Event("contentBlockStop", """{"contentBlockIndex":0}"""),
            Event("messageStop", """{"stopReason":"end_turn"}"""),
            Event("metadata", """{"usage":{"inputTokens":3,"outputTokens":2,"totalTokens":5},"metrics":{"latencyMs":1},"serviceTier":{"type":"priority"}}"""));

        var updates = await CollectAsync(chat);

        var usageUpdate = Assert.Single(updates, u => u.Contents.OfType<UsageContent>().Any());
        Assert.Equal("priority", usageUpdate.AdditionalProperties!["lari.bedrock.service_tier"]);
        Assert.Equal("priority", Lari.AI.Core.Billing.Domain.PricingServiceTiers.Read(usageUpdate.AdditionalProperties));
    }

    [Fact]
    public async Task Stream_WithoutAServiceTierTheUsageUpdateCarriesNoNote()
    {
        var chat = ClientFor(
            Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"text":"hi"}}"""),
            Event("contentBlockStop", """{"contentBlockIndex":0}"""),
            Event("messageStop", """{"stopReason":"end_turn"}"""),
            Event("metadata", """{"usage":{"inputTokens":3,"outputTokens":2,"totalTokens":5},"metrics":{"latencyMs":1}}"""));

        var updates = await CollectAsync(chat);

        var usageUpdate = Assert.Single(updates, u => u.Contents.OfType<UsageContent>().Any());
        Assert.Null(Lari.AI.Core.Billing.Domain.PricingServiceTiers.Read(usageUpdate.AdditionalProperties));
    }

    // ---- Model catalog ----

    private static Mock<AmazonBedrockClient> Catalog(Action<Mock<AmazonBedrockClient>> configure)
    {
        var bedrock = new Mock<AmazonBedrockClient>(RegionEndpoint.USEast1);
        configure(bedrock);
        return bedrock;
    }

    private static BedrockChatClient CatalogClient(Mock<AmazonBedrockClient> bedrock, BedrockOptions? options = null)
        => new(options ?? new BedrockOptions { Region = "us-east-1", ModelId = "x" },
            runtimeClient: new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1).Object, bedrockClient: bedrock.Object);

    [Fact]
    public async Task Catalog_ListsOnDemandModelsAndTheSystemInferenceProfiles_WithCapabilities()
    {
        var bedrock = Catalog(mock =>
        {
            mock.Setup(c => c.ListFoundationModelsAsync(It.IsAny<global::Amazon.Bedrock.Model.ListFoundationModelsRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new global::Amazon.Bedrock.Model.ListFoundationModelsResponse
                {
                    ModelSummaries =
                    [
                        Foundation("amazon.nova-pro-v1:0", "Nova Pro", ["TEXT"], ["ON_DEMAND"]),
                        Foundation("anthropic.claude-sonnet-4-6", "Claude Sonnet 4.6", ["TEXT"], ["INFERENCE_PROFILE"]),
                        Foundation("cohere.embed-v4:0", "Embed", ["EMBEDDING"], ["ON_DEMAND"])
                    ]
                });
            mock.Setup(c => c.ListInferenceProfilesAsync(It.IsAny<global::Amazon.Bedrock.Model.ListInferenceProfilesRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new global::Amazon.Bedrock.Model.ListInferenceProfilesResponse
                {
                    InferenceProfileSummaries =
                    [
                        Profile("us.anthropic.claude-sonnet-4-6", "US Claude Sonnet 4.6"),
                        Profile("global.anthropic.claude-sonnet-4-6", "Global Claude Sonnet 4.6"),
                        Profile("us.cohere.embed-v4:0", "US Embed")
                    ]
                });
        });

        var models = await CatalogClient(bedrock).ListModelsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["amazon.nova-pro-v1:0", "global.anthropic.claude-sonnet-4-6", "us.anthropic.claude-sonnet-4-6"], models.Select(m => m.Id));
        var claude = models.Single(m => m.Id == "us.anthropic.claude-sonnet-4-6");
        Assert.Contains("reasoning_effort", claude.SupportedParameters!);
        Assert.True(claude.Capabilities!["thinking.adaptive"]);
        Assert.True(claude.Capabilities["effort.max"]);
        Assert.False(claude.Capabilities.ContainsKey("effort.xhigh"));
        Assert.True(claude.Capabilities["prompt_caching.1h"]);
    }

    [Fact]
    public async Task Catalog_WithoutTheProfilePermission_KeepsTheFoundationModels()
    {
        var bedrock = Catalog(mock =>
        {
            mock.Setup(c => c.ListFoundationModelsAsync(It.IsAny<global::Amazon.Bedrock.Model.ListFoundationModelsRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new global::Amazon.Bedrock.Model.ListFoundationModelsResponse { ModelSummaries = [Foundation("amazon.nova-pro-v1:0", "Nova Pro", ["TEXT"], ["ON_DEMAND"])] });
            mock.Setup(c => c.ListInferenceProfilesAsync(It.IsAny<global::Amazon.Bedrock.Model.ListInferenceProfilesRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new global::Amazon.Bedrock.Model.AccessDeniedException("no"));
        });

        var models = await CatalogClient(bedrock).ListModelsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["amazon.nova-pro-v1:0"], models.Select(m => m.Id));
    }

    [Fact]
    public async Task Catalog_WhenModelsCannotBeListed_FallsBackToTheStaticCurrentIds()
    {
        var bedrock = Catalog(mock => mock
            .Setup(c => c.ListFoundationModelsAsync(It.IsAny<global::Amazon.Bedrock.Model.ListFoundationModelsRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new global::Amazon.Bedrock.Model.AccessDeniedException("no")));

        var models = await CatalogClient(bedrock).ListModelsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(BedrockModelCatalog.FallbackIds, models.Select(m => m.Id));
        Assert.All(models, model => Assert.True(BedrockModelRules.For(model.Id).IsClaude || BedrockModelRules.For(model.Id).IsNova));
        Assert.Equal("global.amazon.nova-2-lite-v1:0", models[0].Id);
    }

    private static global::Amazon.Bedrock.Model.FoundationModelSummary Foundation(string id, string name, string[] outputs, string[] inference) => new()
    {
        ModelId = id,
        ModelName = name,
        OutputModalities = outputs.ToList(),
        InferenceTypesSupported = inference.ToList()
    };

    private static global::Amazon.Bedrock.Model.InferenceProfileSummary Profile(string id, string name) => new()
    {
        InferenceProfileId = id,
        InferenceProfileName = name,
        Status = global::Amazon.Bedrock.InferenceProfileStatus.ACTIVE
    };

    private static EventStreamMessage Event(string eventType, string json)
    {
        var messageType = new EventStreamHeader(":message-type");
        messageType.SetString("event");
        var eventTypeHeader = new EventStreamHeader(":event-type");
        eventTypeHeader.SetString(eventType);
        return new EventStreamMessage(new List<IEventStreamHeader> { messageType, eventTypeHeader }, Encoding.UTF8.GetBytes(json));
    }

    private sealed class FakeDecoder(IEnumerable<EventStreamMessage> messages) : IEventStreamDecoder
    {
        private readonly Queue<EventStreamMessage> _messages = new(messages);

        public event EventHandler<EventStreamMessageReceivedEventArgs>? MessageReceived;

        public void ProcessData(byte[] data, int offset, int count)
        {
            while (_messages.Count > 0)
            {
                MessageReceived?.Invoke(this, new EventStreamMessageReceivedEventArgs(_messages.Dequeue()));
            }
        }

        public void Dispose()
        {
        }
    }
}
