using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Amazon.Runtime.EventStreams;
using Amazon.Runtime.EventStreams.Internal;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Chat;

/// <summary>A closing call after a tool round, and answers that did not end or cannot be read.</summary>
public sealed class BedrockIncompleteAnswerTests
{
    [Fact]
    public async Task ACallWithNoToolUseAfterAToolRoundStillDefinesTheTools()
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
        using var chat = new BedrockChatClient(Options(), runtimeClient: runtime.Object);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "Hi"),
            new(ChatRole.Assistant, [new FunctionCallContent("t1", "lookup", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("t1", "done")])
        ];

        await chat.GetResponseAsync(messages, new ChatOptions { Tools = [new Lookup()], ToolMode = ChatToolMode.None }, TestContext.Current.CancellationToken);

        Assert.Single(captured!.ToolConfig.Tools);
        Assert.Null(captured.ToolConfig.ToolChoice);
    }

    [Fact]
    public async Task AStreamWithoutItsEndIsAFailureAndRunsNoTool()
    {
        var chat = ClientFor(
            Event("contentBlockStart", """{"contentBlockIndex":0,"start":{"toolUse":{"toolUseId":"t1","name":"lookup"}}}"""));
        var calls = new List<FunctionCallContent>();

        var failure = await Assert.ThrowsAsync<LariException>(() => Collect(chat, calls));

        Assert.Equal(LariErrorCategory.ProviderError, failure.Category);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task UnreadableToolArgumentsFailTheStreamInsteadOfRunningWithoutArguments()
    {
        var chat = ClientFor(
            Event("contentBlockStart", """{"contentBlockIndex":0,"start":{"toolUse":{"toolUseId":"t1","name":"lookup"}}}"""),
            Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"toolUse":{"input":"{\"q\":"}}}"""),
            Event("contentBlockStop", """{"contentBlockIndex":0}"""),
            Event("messageStop", """{"stopReason":"tool_use"}"""));
        var calls = new List<FunctionCallContent>();

        var failure = await Assert.ThrowsAsync<LariException>(() => Collect(chat, calls));

        Assert.Equal(LariErrorCategory.ProviderError, failure.Category);
        Assert.Empty(calls);
    }

    private static BedrockOptions Options() => new() { Region = "us-east-1", ModelId = "us.anthropic.claude-sonnet-4-6" };

    private static async Task Collect(BedrockChatClient chat, List<FunctionCallContent> calls)
    {
        await foreach (var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken))
        {
            calls.AddRange(update.Contents.OfType<FunctionCallContent>());
        }
    }

    private static BedrockChatClient ClientFor(params EventStreamMessage[] messages)
    {
        var runtime = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        runtime.Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConverseStreamResponse
            {
                Stream = new ConverseStreamOutput(new MemoryStream(new byte[] { 0 }), new Decoder(messages)),
                ResponseMetadata = new ResponseMetadata { RequestId = "req-1" }
            });
        return new BedrockChatClient(Options(), runtimeClient: runtime.Object);
    }

    private static EventStreamMessage Event(string eventType, string json)
    {
        var messageType = new EventStreamHeader(":message-type");
        messageType.SetString("event");
        var eventTypeHeader = new EventStreamHeader(":event-type");
        eventTypeHeader.SetString(eventType);
        return new EventStreamMessage(new List<IEventStreamHeader> { messageType, eventTypeHeader }, Encoding.UTF8.GetBytes(json));
    }

    private sealed class Decoder(IEnumerable<EventStreamMessage> messages) : IEventStreamDecoder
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

        public void Dispose() { }
    }

    private sealed class Lookup : AIFunction
    {
        public override string Name => "lookup";
        public override JsonElement JsonSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) => new((object?)null);
    }
}
