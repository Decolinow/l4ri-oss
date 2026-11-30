using Google.Api.Gax;
using Google.Api.Gax.Grpc;
using Google.Cloud.AIPlatform.V1;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.LiveSuites;
using Lari.AI.Providers.Google.Chat;
using Lari.AI.Providers.Google.Configuration;
using Lari.AI.Providers.Google.Embeddings;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;
using ProtobufValue = Google.Protobuf.WellKnownTypes.Value;

namespace Lari.AI.Providers.Google.Tests.Live;

/// <summary>Step names of the Vertex AI live suite.</summary>
internal static class VertexSteps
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
/// The configuration and shared state of one run of the Vertex AI live suite. Vertex AI has no API key: the live run uses
/// the Application Default Credentials of the machine, so the suite checks the identity variables (project, location,
/// model) instead of a key. The dry run is NOT a fake HTTP upstream (the SDK speaks gRPC): it injects in-process fakes of
/// <see cref="PredictionServiceClient"/> and <see cref="ModelServiceClient"/> into the adapter, so the constructors that
/// would resolve credentials and open a channel are never reached.
/// </summary>
internal sealed class VertexLiveRun
{
    public const string DryProject = "dry-run-project";
    public const string DryLocation = "dry-run-location";
    public const string DryModel = "dry-run-gemini";
    public const string DryEmbedModel = "dry-run-embed";

    private static readonly Lazy<VertexLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private VertexLiveRun(LiveSuite suite)
    {
        Suite = suite;
        Calls = new DryCalls();
    }

    /// <summary>The run configured from the process environment, created once so the cost guard spans every scenario.</summary>
    public static VertexLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    /// <summary>Counts the calls the in-process fakes served (dry run only).</summary>
    public DryCalls Calls { get; }

    public static VertexLiveRun Create(Func<string, string?> env)
        => new(LiveSuite.Create(
            "vertex", env, VertexSteps.All, VertexSteps.Free, usesApiKey: false,
            dryDefaults: new Dictionary<string, string>
            {
                ["PROJECT_ID"] = DryProject, ["LOCATION"] = DryLocation, ["MODEL"] = DryModel, ["EMBED_MODEL"] = DryEmbedModel
            },
            secretSuffixes: ["PROJECT_ID"]));

    /// <summary>The variables every scenario needs: the identity of the dedicated project and the model.</summary>
    public static readonly string[] Identity = ["PROJECT_ID", "LOCATION", "MODEL"];

    /// <summary>Starts a scenario: skips the test unless the gate lets it run.</summary>
    public static VertexLiveRun Begin(string step, decimal estimatedCostUsd, params string[] extraRequired)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, estimatedCostUsd, [.. Identity, .. extraRequired]);
        return run;
    }

    public string Project => Suite.Variable("PROJECT_ID") ?? throw new InvalidOperationException("LARI_TEST_LIVE_VERTEX_PROJECT_ID is not set.");

    public string Model => Suite.Variable("MODEL") ?? throw new InvalidOperationException("LARI_TEST_LIVE_VERTEX_MODEL is not set.");

    private VertexAIOptions Options(string? projectOverride = null) => new()
    {
        ProjectId = projectOverride ?? Project,
        Location = Suite.Variable("LOCATION") ?? throw new InvalidOperationException("LARI_TEST_LIVE_VERTEX_LOCATION is not set."),
        ModelId = Model,
        EmbedModel = Suite.Variable("EMBED_MODEL") ?? new VertexAIOptions().EmbedModel
    };

    /// <summary>Builds the chat client. Dry run: over in-process fakes. Live: the adapter's own clients with Application Default Credentials.</summary>
    public VertexAIChatClient CreateChat(string? projectOverride = null)
    {
        var options = Options(projectOverride);
        return Suite.DryRun
            ? new VertexAIChatClient(options, DryPrediction(options), DryModels())
            : new VertexAIChatClient(options);
    }

    public ChatLiveTarget Target() => new()
    {
        Suite = Suite,
        Model = Model,
        CreateChat = _ => CreateChat(),
        CreateEmbedder = Suite.Variable("EMBED_MODEL") is null
            ? null
            : () => Suite.DryRun
                ? new VertexAIEmbeddingGenerator(Options(), DryPrediction(Options()))
                : new VertexAIEmbeddingGenerator(Options()),
        AllowEmptyModelList = true,
        ListsModelsNote = "list=project models plus a static list of the current GA publisher ids (the project listing never returns the Google publisher models, so the project part is usually empty; a configured model outside the static list is recorded, not failed)"
    };

    /// <summary>
    /// The bad-credential scenario: a project id that does not exist. The adapter must map the failure to a stable
    /// category and neither the message nor anything else may carry a token, a key or an account id.
    /// </summary>
    public async Task RejectsABadCredentialAsync(LiveScenario s)
    {
        var badProject = "lari-live-no-such-project-" + Guid.NewGuid().ToString("N")[..8];
        using var chat = CreateChat(badProject);
        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => chat.GetResponseAsync([new ChatMessage(ChatRole.User, ChatLiveScenarios.Prompt)], new ChatOptions { MaxOutputTokens = 16 }, s.Token));

        var lari = Assert.IsType<LariException>(error);
        Assert.True(lari.Category is LariErrorCategory.Unauthorized or LariErrorCategory.InvalidRequest,
            $"Unexpected category {lari.Category}: expected Unauthorized or InvalidRequest for a project that does not exist.");
        Assert.DoesNotContain(Project, lari.Message, StringComparison.Ordinal);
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

    /// <summary>The adapter's own assumption of the Vertex wire shape (taken from its fake-client tests), not a recording of the service.</summary>
    private PredictionServiceClient DryPrediction(VertexAIOptions options)
    {
        GenerateContentResponse Respond(GenerateContentRequest request)
        {
            Calls.Hit();
            if (!request.Model.StartsWith($"projects/{options.ProjectId}/", StringComparison.Ordinal) || options.ProjectId != Project)
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, $"Permission denied on resource project {options.ProjectId}."));
            }

            var hasTools = request.Tools.Count > 0;
            var hasResult = request.Contents.Any(c => c.Parts.Any(p => p.FunctionResponse is not null));
            var part = hasTools && !hasResult
                ? new Part { FunctionCall = new FunctionCall { Name = "get_time", Args = new Struct() } }
                : new Part { Text = hasResult ? "It is 12:00 UTC." : "ok" };
            return new GenerateContentResponse
            {
                ResponseId = "dryrun-1",
                ModelVersion = options.ModelId,
                Candidates = { new Candidate { Content = new Content { Role = "model", Parts = { part } }, FinishReason = Candidate.Types.FinishReason.Stop } },
                UsageMetadata = new GenerateContentResponse.Types.UsageMetadata { PromptTokenCount = 12, CandidatesTokenCount = 2, TotalTokenCount = 14 }
            };
        }

        var client = new Mock<PredictionServiceClient>();
        client.Setup(c => c.GenerateContentAsync(It.IsAny<GenerateContentRequest>(), It.IsAny<CancellationToken>()))
            .Returns((GenerateContentRequest request, CancellationToken _) => Task.FromResult(Respond(request)));
        client.Setup(c => c.StreamGenerateContent(It.IsAny<GenerateContentRequest>(), It.IsAny<CallSettings>()))
            .Returns((GenerateContentRequest request, CallSettings _) => new DryStream(Respond(request)));
        client.Setup(c => c.PredictAsync(It.IsAny<PredictRequest>(), It.IsAny<CallSettings>()))
            .Returns((PredictRequest request, CallSettings _) =>
            {
                Calls.Hit();
                var values = new ListValue();
                foreach (var v in new[] { 0.1, 0.2, 0.3, 0.4 }) values.Values.Add(ProtobufValue.ForNumber(v));
                var embeddings = new Struct();
                embeddings.Fields["values"] = ProtobufValue.ForList(values.Values.ToArray());
                var prediction = new Struct();
                prediction.Fields["embeddings"] = ProtobufValue.ForStruct(embeddings);
                var response = new PredictResponse();
                foreach (var instance in request.Instances) response.Predictions.Add(ProtobufValue.ForStruct(prediction));
                return Task.FromResult(response);
            });
        return client.Object;
    }

    private ModelServiceClient DryModels()
    {
        var model = new Model { Name = $"projects/{DryProject}/locations/{DryLocation}/models/{DryModel}", DisplayName = "Dry Run Gemini" };
        var paged = new Mock<PagedAsyncEnumerable<ListModelsResponse, Model>>();
        paged.Setup(e => e.GetAsyncEnumerator(It.IsAny<CancellationToken>())).Returns(() => { Calls.Hit(); return new DryEnumerator<Model>([model]); });
        var client = new Mock<ModelServiceClient>();
        client.Setup(c => c.ListModelsAsync(It.IsAny<ListModelsRequest>(), It.IsAny<CallSettings>())).Returns(paged.Object);
        return client.Object;
    }

    private sealed class DryEnumerator<T>(IEnumerable<T> items) : IAsyncEnumerator<T>
    {
        private readonly IEnumerator<T> _inner = items.GetEnumerator();

        public T Current => _inner.Current;

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(_inner.MoveNext());

        public ValueTask DisposeAsync() { _inner.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class DryReader(GenerateContentResponse response) : IAsyncStreamReader<GenerateContentResponse>
    {
        private bool _served;

        public GenerateContentResponse Current => response;

        public Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (_served) return Task.FromResult(false);
            _served = true;
            return Task.FromResult(true);
        }
    }

    private sealed class DryStream(GenerateContentResponse response) : PredictionServiceClient.StreamGenerateContentStream
    {
        private readonly AsyncServerStreamingCall<GenerateContentResponse> _call = new(
            new DryReader(response), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });

        public override AsyncServerStreamingCall<GenerateContentResponse> GrpcCall => _call;
    }
}
