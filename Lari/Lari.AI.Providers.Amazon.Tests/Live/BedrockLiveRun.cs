using System.Text;
using Amazon;
using Amazon.Bedrock;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Amazon.Runtime.Documents;
using Amazon.Runtime.EventStreams;
using Amazon.Runtime.EventStreams.Internal;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.LiveSuites;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Embeddings;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Providers.Amazon.Tests.Live;

/// <summary>Step names of the Bedrock live suite.</summary>
internal static class BedrockSteps
{
    public const string Models = "models";
    public const string Completion = "completion";
    public const string Streaming = "streaming";
    public const string Tools = "tools";
    public const string Embeddings = "embeddings";
    public const string Errors = "errors";

    public static readonly string[] All = [Models, Completion, Streaming, Tools, Embeddings, Errors];

    /// <summary>Steps that consume no tokens: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [Models, Errors];
}

/// <summary>
/// The configuration and shared state of one run of the Bedrock live suite. Bedrock has no single API key: the live run
/// uses the standard AWS credential chain or a named profile, so the suite checks the identity variables (region, model)
/// instead of a key. The dry run is NOT a fake HTTP upstream (the AWS SDK signs its requests and Converse streaming is a
/// binary event stream): it injects in-process fakes of <see cref="AmazonBedrockRuntimeClient"/> and
/// <see cref="AmazonBedrockClient"/> into the adapter, built over obviously fake static credentials, so the credential
/// chain is never consulted and nothing can reach AWS.
/// </summary>
internal sealed class BedrockLiveRun
{
    public const string DryRegion = "us-east-1";
    public const string DryModel = "dry-run.chat-v1";
    public const string DryEmbedModel = "dry-run.embed-v1";
    public const string DefaultNoAccessModel = "lari.live-test-no-access-v1:0";

    private static readonly Lazy<BedrockLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private BedrockLiveRun(LiveSuite suite)
    {
        Suite = suite;
        Calls = new DryCalls();
    }

    /// <summary>The run configured from the process environment, created once so the cost guard spans every scenario.</summary>
    public static BedrockLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    /// <summary>Counts the calls the in-process fakes served (dry run only).</summary>
    public DryCalls Calls { get; }

    public static BedrockLiveRun Create(Func<string, string?> env)
        => new(LiveSuite.Create(
            "bedrock", env, BedrockSteps.All, BedrockSteps.Free, usesApiKey: false,
            dryDefaults: new Dictionary<string, string>
            {
                ["REGION"] = DryRegion, ["MODEL"] = DryModel, ["EMBED_MODEL"] = DryEmbedModel
            },
            secretSuffixes: ["PROFILE"]));

    /// <summary>The variables every scenario needs: the region and the model.</summary>
    public static readonly string[] Identity = ["REGION", "MODEL"];

    /// <summary>Starts a scenario: skips the test unless the gate lets it run.</summary>
    public static BedrockLiveRun Begin(string step, decimal estimatedCostUsd, params string[] extraRequired)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, estimatedCostUsd, [.. Identity, .. extraRequired]);
        return run;
    }

    public string Model => Suite.Variable("MODEL") ?? throw new InvalidOperationException("LARI_TEST_LIVE_BEDROCK_MODEL is not set.");

    public string NoAccessModel => Suite.Variable("NO_ACCESS_MODEL") ?? DefaultNoAccessModel;

    private BedrockOptions Options(string? modelOverride = null) => new()
    {
        Region = Suite.Variable("REGION") ?? throw new InvalidOperationException("LARI_TEST_LIVE_BEDROCK_REGION is not set."),
        ModelId = modelOverride ?? Model,
        EmbedModel = Suite.Variable("EMBED_MODEL") ?? new BedrockOptions().EmbedModel,
        ProfileName = Suite.DryRun ? null : Suite.Variable("PROFILE"),
        // Raw behavior: the SDK retries throttling by default, which would hide a 429 and repeat a charged call.
        MaxRetries = 0,
        Timeout = TimeSpan.FromSeconds(Math.Clamp(Suite.MaxDuration.TotalSeconds + 5, 5, 3600))
    };

    /// <summary>Builds the chat client. Dry run: over in-process fakes. Live: the adapter's own clients with the AWS credential chain or the named profile.</summary>
    public BedrockChatClient CreateChat(string? modelOverride = null)
    {
        var options = Options(modelOverride);
        return Suite.DryRun
            ? new BedrockChatClient(options, DryRuntime(), DryControlPlane())
            : new BedrockChatClient(options);
    }

    public ChatLiveTarget Target() => new()
    {
        Suite = Suite,
        Model = Model,
        CreateChat = _ => CreateChat(),
        CreateEmbedder = Suite.Variable("EMBED_MODEL") is null ? null : CreateEmbedder,
        ListsModelsNote = "list=on-demand foundation models of the region with text output plus its system-defined inference profiles (needs bedrock:ListFoundationModels and bedrock:ListInferenceProfiles; without the first the static fallback list is returned)"
    };

    /// <summary>
    /// The embedding generator. The adapter's embedding generator ignores <see cref="BedrockOptions.ProfileName"/> (it only
    /// reads the access key options), so the live run hands it a runtime client built from the same credentials as the chat client.
    /// </summary>
    private IEmbeddingGenerator<string, Embedding<float>> CreateEmbedder()
    {
        var options = Options();
        if (Suite.DryRun) return new BedrockEmbeddingGenerator(options, DryRuntime());
        var config = new AmazonBedrockRuntimeConfig
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region),
            MaxErrorRetry = 0,
            Timeout = options.Timeout
        };
        var credentials = BedrockChatClient.ResolveCredentials(options);
        return new BedrockEmbeddingGenerator(
            options, credentials is null ? new AmazonBedrockRuntimeClient(config) : new AmazonBedrockRuntimeClient(credentials, config));
    }

    /// <summary>
    /// The bad-credential scenario: a model the account has no access to (or that does not exist). The adapter must map the
    /// failure to a stable category and neither the message nor anything else may carry a key, a token or an account id.
    /// </summary>
    public async Task RejectsABadCredentialAsync(LiveScenario s)
    {
        using var chat = CreateChat(NoAccessModel);
        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => chat.GetResponseAsync([new ChatMessage(ChatRole.User, ChatLiveScenarios.Prompt)], new ChatOptions { MaxOutputTokens = 16 }, s.Token));

        var lari = Assert.IsType<LariException>(error);
        Assert.True(lari.Category is LariErrorCategory.Unauthorized or LariErrorCategory.InvalidRequest,
            $"Unexpected category {lari.Category}: expected Unauthorized (no access) or InvalidRequest (unknown model).");
        Assert.True(lari.Message == Suite.Redact(lari.Message), "The error message contains something the redactor treats as a secret (a key, token, 12-digit account number or ARN). A false positive is possible when the text says token or secret next to a long word: read the message before recording a Failed.");
        s.Note($"category={lari.Category}; message_has_no_secret_shapes=true");
    }

    // ---- In-process fakes of the SDK clients (dry run only) ----

    internal sealed class DryCalls
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Hit() => Interlocked.Increment(ref _count);
    }

    private static BasicAWSCredentials FakeCredentials() => new("dry-run-access-key-id", "dry-run-secret-access-key");

    /// <summary>The adapter's own assumption of the Converse wire shape (taken from its fake-client tests), not a recording of the service.</summary>
    private AmazonBedrockRuntimeClient DryRuntime()
    {
        var noAccess = NoAccessModel;

        void CheckModel(string modelId)
        {
            Calls.Hit();
            if (modelId == noAccess) throw new AccessDeniedException("You don't have access to the model with the specified model ID.");
        }

        static bool WantsTool(bool hasTools, IEnumerable<Message> messages)
            => hasTools && !messages.Any(m => m.Content.Any(c => c.ToolResult is not null));

        var runtime = new Mock<AmazonBedrockRuntimeClient>(FakeCredentials(), RegionEndpoint.USEast1);
        runtime.Setup(c => c.ConverseAsync(It.IsAny<ConverseRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ConverseRequest request, CancellationToken _) =>
            {
                CheckModel(request.ModelId);
                var hasResult = request.Messages.Any(m => m.Content.Any(c => c.ToolResult is not null));
                var block = WantsTool(request.ToolConfig?.Tools.Count > 0, request.Messages)
                    ? new ContentBlock
                    {
                        ToolUse = new ToolUseBlock { ToolUseId = "tooluse_dryrun_1", Name = "get_time", Input = Document.FromObject(new Dictionary<string, object?>()) }
                    }
                    : new ContentBlock { Text = hasResult ? "It is 12:00 UTC." : "ok" };
                return Task.FromResult(new ConverseResponse
                {
                    Output = new ConverseOutput { Message = new Message { Role = ConversationRole.Assistant, Content = [block] } },
                    StopReason = new StopReason(block.ToolUse is null ? "end_turn" : "tool_use"),
                    Usage = new TokenUsage { InputTokens = 12, OutputTokens = 2, TotalTokens = 14 },
                    ResponseMetadata = new ResponseMetadata { RequestId = "dryrun-req-1" }
                });
            });
        runtime.Setup(c => c.ConverseStreamAsync(It.IsAny<ConverseStreamRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ConverseStreamRequest request, CancellationToken _) =>
            {
                CheckModel(request.ModelId);
                var decoder = new DryEventStreamDecoder(
                [
                    Message("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"type":"text","text":"ok"}}"""),
                    Message("messageStop", """{"stopReason":"end_turn"}"""),
                    Message("metadata", """{"usage":{"inputTokens":12,"outputTokens":2,"totalTokens":14}}""")
                ]);
                return Task.FromResult(new ConverseStreamResponse
                {
                    Stream = new ConverseStreamOutput(new MemoryStream(new byte[] { 0 }), decoder),
                    ResponseMetadata = new ResponseMetadata { RequestId = "dryrun-req-2" }
                });
            });
        runtime.Setup(c => c.InvokeModelAsync(It.IsAny<InvokeModelRequest>(), It.IsAny<CancellationToken>()))
            .Returns((InvokeModelRequest request, CancellationToken _) =>
            {
                CheckModel(request.ModelId);
                return Task.FromResult(new InvokeModelResponse
                {
                    Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"embedding":[0.1,0.2,0.3,0.4],"inputTextTokenCount":1}"""))
                });
            });
        return runtime.Object;
    }

    private AmazonBedrockClient DryControlPlane()
    {
        var bedrock = new Mock<AmazonBedrockClient>(FakeCredentials(), RegionEndpoint.USEast1);
        bedrock.Setup(c => c.ListFoundationModelsAsync(It.IsAny<global::Amazon.Bedrock.Model.ListFoundationModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Calls.Hit();
                return Task.FromResult(new global::Amazon.Bedrock.Model.ListFoundationModelsResponse
                {
                    ModelSummaries =
                    [
                        new global::Amazon.Bedrock.Model.FoundationModelSummary
                        {
                            ModelId = DryModel, ModelName = "Dry Run Chat", OutputModalities = new List<string> { "TEXT" }
                        },
                        new global::Amazon.Bedrock.Model.FoundationModelSummary
                        {
                            ModelId = DryEmbedModel, ModelName = "Dry Run Embed", OutputModalities = new List<string> { "EMBEDDING" }
                        }
                    ]
                });
            });
        return bedrock.Object;
    }

    private static EventStreamMessage Message(string eventType, string json)
    {
        var messageType = new EventStreamHeader(":message-type");
        messageType.SetString("event");
        var eventTypeHeader = new EventStreamHeader(":event-type");
        eventTypeHeader.SetString(eventType);
        return new EventStreamMessage(new List<IEventStreamHeader> { messageType, eventTypeHeader }, Encoding.UTF8.GetBytes(json));
    }

    private sealed class DryEventStreamDecoder(IEnumerable<EventStreamMessage> messages) : IEventStreamDecoder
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
