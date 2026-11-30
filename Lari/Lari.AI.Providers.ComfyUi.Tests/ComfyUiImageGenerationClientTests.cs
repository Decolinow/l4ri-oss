using System.Net;
using System.Text.Json.Nodes;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.ComfyUi.Concurrency;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Media;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.ComfyUi.Tests.ComfyUiTestSupport;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiImageGenerationClientTests
{
    private static ImageGenerationRequest Request(string? aspect = null, int count = 1)
        => new("a quiet harbor at dawn", [], aspect, count);

    private static ComfyUiOptions Img2ImgOptions()
        => Options(options => options.ImageToImageWorkflowTemplate = FixtureFile.ReadText("workflow-img2img.json"));

    private static JsonNode Graph(FakeComfyServer server) => server.LastSubmitBody!["prompt"]!;

    [Fact]
    public async Task Generate_RunsTheWholeFlow_AndReturnsTheImage()
    {
        var server = new FakeComfyServer { History = ["{}", "{}", "history-success.json"], ListSubmittedJob = true };
        var delays = new List<TimeSpan>();
        var client = server.Client(Options(o => o.PollIntervalSeconds = 1.5), delay: (span, _) => { delays.Add(span); return Task.CompletedTask; });

        var result = await client.GenerateAsync(Request());

        var image = Assert.Single(result.Images);
        Assert.Equal(FixtureFile.ReadBytes("output.png"), image.Content);
        Assert.Equal("image/png", image.ContentType);
        Assert.Null(image.Usage);
        Assert.Equal(server.LastPromptId, image.ProviderRequestId);
        Assert.Equal("comfyui", result.ProviderName);
        Assert.Equal(Checkpoint, result.ModelId);
        Assert.Equal(3, server.HistoryCalls);
        Assert.Equal([TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1.5)], delays);

        var paths = server.Handler.Requests.Select(r => $"{r.Method} {r.Uri!.AbsolutePath}").ToArray();
        Assert.Equal(
            ["GET /queue", "POST /prompt", $"GET /history/{server.LastPromptId}", "GET /queue", $"GET /history/{server.LastPromptId}", "GET /queue", $"GET /history/{server.LastPromptId}", "GET /view"],
            paths);
        Assert.All(server.Handler.Requests, r => Assert.Equal($"Bearer {Token}", r.Header("Authorization")));
        Assert.DoesNotContain(server.Handler.Requests, r => r.Uri!.ToString().Contains(Token));
    }

    [Fact]
    public async Task Generate_WithOneReference_UploadsUsesTheImg2ImgGraphAndDeletesTheInput()
    {
        var server = new FakeComfyServer();
        var reference = new ReferenceAsset(
            "tenant/private/photo.png",
            "image/png",
            Content: FixtureFile.ReadBytes("output.png"));
        var client = server.Client(options: Img2ImgOptions());

        var result = await client.GenerateAsync(new ImageGenerationRequest("make it a warm studio portrait", [reference]));

        Assert.Single(result.Images);
        Assert.Equal(1, server.ReferenceUploads);
        Assert.Equal(1, server.ReferenceDeletes);
        Assert.Equal(server.LastPromptId, server.LastReferenceId);
        var graph = Graph(server);
        Assert.Equal($"lari_ref_{server.LastPromptId}.png", (string)graph["4"]!["inputs"]!["image"]!);
        Assert.Equal(0.45, (double)graph["7"]!["inputs"]!["denoise"]!);

        var referenceRequests = server.Handler.Requests
            .Where(request => request.Uri!.AbsolutePath.StartsWith("/lari/references/", StringComparison.Ordinal))
            .Select(request => $"{request.Method} {request.Uri!.AbsolutePath}")
            .ToArray();
        Assert.Equal(
            [$"POST /lari/references/{server.LastPromptId}", $"DELETE /lari/references/{server.LastPromptId}"],
            referenceRequests);
    }

    [Fact]
    public async Task Edit_AdaptsTheImageEditPortToTheImg2ImgWorkflow()
    {
        var server = new FakeComfyServer();
        var client = server.Client(options: Img2ImgOptions());

        var result = await ((IImageEditingClient)client).EditAsync(
            new ImageEditRequest("turn this into a warm studio portrait", FixtureFile.ReadBytes("output.png"), "image/png"));

        Assert.Single(result.Images);
        Assert.Equal(1, server.ReferenceUploads);
        Assert.Equal(1, server.ReferenceDeletes);
        Assert.NotNull(Graph(server)["4"]!["inputs"]!["image"]);
    }

    [Fact]
    public async Task Edit_RefusesAMaskBecauseTheWorkflowDoesNotSupportInpainting()
    {
        var server = new FakeComfyServer();
        var client = server.Client(options: Img2ImgOptions());

        await Assert.ThrowsAsync<ArgumentException>(() => ((IImageEditingClient)client).EditAsync(
            new ImageEditRequest("edit", FixtureFile.ReadBytes("output.png"), "image/png", Mask: "mask")));

        Assert.Empty(server.Handler.Requests);
    }

    [Fact]
    public async Task Generate_WhenImg2ImgSubmitFails_StillDeletesTheUploadedReference()
    {
        var server = new FakeComfyServer
        {
            Override = request => request.RequestUri!.AbsolutePath == "/prompt"
                ? HttpResponses.Json(HttpStatusCode.BadRequest, """{"error":"invalid workflow"}""")
                : null
        };
        var reference = new ReferenceAsset("key", "image/png", Content: FixtureFile.ReadBytes("output.png"));

        await Assert.ThrowsAsync<ComfyUiException>(() =>
            server.Client(options: Img2ImgOptions()).GenerateAsync(new ImageGenerationRequest("a portrait", [reference])));

        Assert.Equal(1, server.ReferenceUploads);
        Assert.Equal(1, server.ReferenceDeletes);
    }

    [Fact]
    public async Task Submit_WithImg2ImgKeepsTheReferenceUntilTheDurableJobIsRead()
    {
        var server = new FakeComfyServer();
        var reference = new ReferenceAsset("key", "image/png", Content: FixtureFile.ReadBytes("output.png"));
        var client = server.Client(options: Img2ImgOptions());

        var handle = await client.SubmitAsync(new ImageGenerationRequest("a portrait", [reference]));

        Assert.Equal(1, server.ReferenceUploads);
        Assert.Equal(0, server.ReferenceDeletes);
        await client.GetResultAsync(handle);
        Assert.Equal(1, server.ReferenceDeletes);
    }

    [Fact]
    public async Task Submit_SendsOwnClientIdAndPromptId_AndTheRenderedGraph()
    {
        var server = new FakeComfyServer();

        await server.Client().GenerateAsync(Request("16:9"));

        var body = server.LastSubmitBody!;
        var promptId = (string)body["prompt_id"]!;
        Assert.True(Guid.TryParseExact(promptId, "D", out _));
        Assert.StartsWith("lari-", (string)body["client_id"]!);
        var graph = Graph(server);
        Assert.Equal(12345, (long)graph["3"]!["inputs"]!["seed"]!);
        Assert.Equal(1344, (int)graph["5"]!["inputs"]!["width"]!);
        Assert.Equal(768, (int)graph["5"]!["inputs"]!["height"]!);
        Assert.Equal(Checkpoint, (string)graph["4"]!["inputs"]!["ckpt_name"]!);
        Assert.Equal("a quiet harbor at dawn, high quality", (string)graph["6"]!["inputs"]!["text"]!);
    }

    [Fact]
    public async Task Handles_UseUuidPromptIdsAndCarryTheirTenantScopeOutsideTheId()
    {
        var server = new FakeComfyServer();
        var tenantA = server.Client(options: Options(options => options.Scope = "tenant-a"));

        var handle = await tenantA.SubmitAsync(Request());

        Assert.True(Guid.TryParseExact(handle.ProviderRequestId, "D", out _));
        Assert.Equal(tenantA.ScopeFingerprint, handle.ProviderData!["scope_fingerprint"]);
        var tenantB = server.Client(options: Options(options => options.Scope = "tenant-b"));

        await Assert.ThrowsAsync<ArgumentException>(() => tenantB.GetStatusAsync(handle));

        Assert.Single(server.Posts("/prompt"));
        Assert.DoesNotContain(server.Handler.Requests, request => request.Uri!.AbsolutePath.StartsWith("/history/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Generate_RefusesInvalidRequests_BeforeAnyNetworkCall()
    {
        var server = new FakeComfyServer();
        var client = server.Client();
        var reference = new ReferenceAsset("key", "image/png", Content: [1, 2, 3]);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(new(" ", [])));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(new("p", [reference])));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(Request("4:3")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(Request(count: 9)));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(new("p", [], OutputFormat: "jpeg")));

        Assert.Empty(server.Handler.Requests);
    }

    [Fact]
    public async Task Generate_Img2ImgValidatesReferenceCountBytesAndMimeBeforeNetwork()
    {
        var server = new FakeComfyServer();
        var validBytes = FixtureFile.ReadBytes("output.png");
        var client = server.Client(options: Img2ImgOptions());
        var invalidBytes = new ReferenceAsset("key", "image/png", Content: [1, 2, 3]);
        var wrongMime = new ReferenceAsset("key", "image/jpeg", Content: validBytes);
        var unmaterialized = new ReferenceAsset("key", "image/png");
        var valid = new ReferenceAsset("key", "image/png", Content: validBytes);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.GenerateAsync(new ImageGenerationRequest("p", [unmaterialized])));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.GenerateAsync(new ImageGenerationRequest("p", [invalidBytes])));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.GenerateAsync(new ImageGenerationRequest("p", [wrongMime])));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.GenerateAsync(new ImageGenerationRequest("p", [valid, valid])));
        await Assert.ThrowsAsync<ComfyUiException>(() =>
            server.Client(options: Options(options =>
            {
                options.ImageToImageWorkflowTemplate = FixtureFile.ReadText("workflow-img2img.json");
                options.ImageToImageDenoise = 1.1;
            })).GenerateAsync(new ImageGenerationRequest("p", [valid])));

        Assert.Empty(server.Handler.Requests);
    }

    [Fact]
    public async Task Generate_RefusesACountOrRatioTheTemplateCannotApply()
    {
        var template = FixtureFile.ReadText("workflow-sdxl.json")
            .Replace("\"{{count}}\"", "1").Replace("\"{{width}}\"", "1024").Replace("\"{{height}}\"", "1024");
        var server = new FakeComfyServer();
        var client = server.Client(Options(o => o.WorkflowTemplate = template));

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(Request(count: 2)));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(Request("16:9")));
        Assert.Empty(server.Handler.Requests);
    }

    [Fact]
    public async Task Generate_RendersTheCountIntoTheBatchSize()
    {
        var server = new FakeComfyServer { History = ["history-success-two.json"] };

        await server.Client().GenerateAsync(Request(count: 2));

        Assert.Equal(2, (int)Graph(server)["5"]!["inputs"]!["batch_size"]!);
    }

    [Fact]
    public void Construction_RefusesABadTemplateOrBaseUrl_WithoutSendingAnything()
    {
        var server = new FakeComfyServer();

        var invalid = Assert.Throws<ComfyUiException>(
            () => server.Client(Options(o => o.WorkflowTemplate = "{\"1\":{\"class_type\":\"LoadImage\",\"inputs\":{}}}")));
        Assert.Equal(ComfyUiErrorCategory.InvalidWorkflow, invalid.Category);
        Assert.Throws<ArgumentException>(() => server.Client(Options(o => o.BaseUrl = "http://example.com:8188")));
        Assert.Throws<ArgumentException>(() => server.Client(Options(o => o.BaseUrl = "http://169.254.169.254")));
        Assert.Empty(server.Handler.Requests);
    }

    [Fact]
    public async Task FullQueue_IsATransientFailure_AndNothingIsSubmitted()
    {
        var server = new FakeComfyServer { Queue = "queue-full.json" };

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client(Options(o => o.MaxQueueDepth = 5)).GenerateAsync(Request()));

        Assert.Equal(ComfyUiErrorCategory.QueueFull, failure.Category);
        Assert.True(failure.IsTransient);
        Assert.Empty(server.Posts("/prompt"));

        var roomy = new FakeComfyServer { Queue = "queue-full.json" };
        await roomy.Client(Options(o => o.MaxQueueDepth = 6)).GenerateAsync(Request());
        Assert.Single(roomy.Posts("/prompt"));
    }

    [Fact]
    public async Task ExecutionError_IsPermanentForTheRequest_BoundedAndCarriesTheHandle()
    {
        var server = new FakeComfyServer { History = ["history-error.json"] };

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client().GenerateAsync(Request()));

        Assert.Equal(ComfyUiErrorCategory.ExecutionFailed, failure.Category);
        Assert.False(failure.IsTransient);
        Assert.DoesNotContain('\n', failure.Message);
        Assert.Equal(server.LastPromptId, failure.Handle!.ProviderRequestId);
        Assert.Single(server.Posts("/prompt"));
    }

    [Fact]
    public async Task OutOfMemory_IsTransient()
    {
        var server = new FakeComfyServer { History = ["history-oom.json"] };

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client().GenerateAsync(Request()));

        Assert.Equal(ComfyUiErrorCategory.Unavailable, failure.Category);
        Assert.True(failure.IsTransient);
    }

    [Fact]
    public async Task OnlyTemporaryOutputs_AreAFailure()
    {
        var server = new FakeComfyServer { History = ["history-temp-only.json"] };

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client().GenerateAsync(Request()));

        Assert.Contains("no_output", failure.Message);
        Assert.DoesNotContain(server.Handler.Requests, r => r.Uri!.AbsolutePath == "/view");
    }

    [Fact]
    public async Task AnOutputNameThatEscapesTheFolder_IsRefusedWithoutADownload()
    {
        var server = new FakeComfyServer { History = ["history-traversal.json"] };

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client().GenerateAsync(Request()));

        Assert.Equal(ComfyUiErrorCategory.InvalidOutput, failure.Category);
        Assert.DoesNotContain(server.Handler.Requests, r => r.Uri!.AbsolutePath == "/view");
    }

    [Fact]
    public async Task Deadline_ThrowsAnUnknownOutcomeWithTheHandle_ForReconciliation()
    {
        var server = new FakeComfyServer { History = ["{}"], ListSubmittedJob = true };
        var time = new StepTimeProvider(TimeSpan.FromSeconds(1));
        var client = server.Client(Options(o => o.TimeoutSeconds = 5), time: time);

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => client.GenerateAsync(Request()));

        Assert.Equal(ComfyUiErrorCategory.Timeout, failure.Category);
        Assert.True(failure.IsOutcomeUnknown);
        Assert.True(failure.IsTransient);
        Assert.Equal(server.LastPromptId, failure.Handle!.ProviderRequestId);
        Assert.Single(server.Posts("/prompt"));
    }

    [Fact]
    public async Task SubmitFailures_MapByKind_AndAreNeverRetried()
    {
        foreach (var (status, category, transient) in new[]
        {
            (HttpStatusCode.BadRequest, ComfyUiErrorCategory.InvalidWorkflow, false),
            (HttpStatusCode.Unauthorized, ComfyUiErrorCategory.Unauthorized, false),
            (HttpStatusCode.Forbidden, ComfyUiErrorCategory.Unauthorized, false),
            (HttpStatusCode.ServiceUnavailable, ComfyUiErrorCategory.Unavailable, true),
            (HttpStatusCode.BadGateway, ComfyUiErrorCategory.Unavailable, true)
        })
        {
            var server = new FakeComfyServer
            {
                Override = r => r.RequestUri!.AbsolutePath == "/prompt"
                    ? HttpResponses.Json(status, FixtureFile.ReadText("error-node-errors.json"))
                    : null
            };

            var failure = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client().GenerateAsync(Request()));

            Assert.Equal(category, failure.Category);
            Assert.Equal(transient, failure.IsTransient);
            Assert.Single(server.Posts("/prompt"));
            Assert.DoesNotContain(Token, failure.Message);
            Assert.DoesNotContain("secret-prompt-text", failure.Message);
        }
    }

    [Fact]
    public async Task ABadGatewayOnSubmit_MayHaveBeenAccepted_SoTheHandleIsReturned()
    {
        var server = new FakeComfyServer
        {
            History = ["{}"],
            Override = r => r.RequestUri!.AbsolutePath == "/prompt" ? HttpResponses.Status(HttpStatusCode.GatewayTimeout) : null
        };
        var client = server.Client();
        var request = Request();

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => client.SubmitAsync(request, "key-1"));

        Assert.True(failure.IsOutcomeUnknown);
        Assert.NotNull(failure.Handle);
        Assert.Single(server.Posts("/prompt"));
    }

    [Fact]
    public async Task Submit_WithTheSameIdempotencyKey_NeverGeneratesTwice()
    {
        var server = new FakeComfyServer { History = ["{}"] };
        var first = await server.Client().SubmitAsync(Request(), "job-42");
        Assert.Single(server.Posts("/prompt"));

        // The process restarts: a new client asks again with the same key. The job is now in the history.
        server.History = ["history-success.json"];
        var second = await server.Client().SubmitAsync(Request(), "job-42");

        Assert.Equal(first.ProviderRequestId, second.ProviderRequestId);
        Assert.Single(server.Posts("/prompt"));
    }

    [Fact]
    public async Task Submit_WithAKeyWhoseJobIsStillQueued_DoesNotSubmitAgain()
    {
        var server = new FakeComfyServer { History = ["{}"] };
        var first = await server.Client().SubmitAsync(Request(), "job-43");
        server.QueueFor = _ => $"{{\"queue_running\":[],\"queue_pending\":[[7,\"{first.ProviderRequestId}\",{{}},{{}},[\"9\"]]]}}";

        var second = await server.Client().SubmitAsync(Request(), "job-43");

        Assert.Equal(first.ProviderRequestId, second.ProviderRequestId);
        Assert.Single(server.Posts("/prompt"));
    }

    [Fact]
    public async Task Submit_WithDifferentKeys_GivesDifferentPromptIds()
    {
        var server = new FakeComfyServer { History = ["{}"] };

        var a = await server.Client().SubmitAsync(Request(), "key-a");
        var b = await server.Client().SubmitAsync(Request(), "key-b");

        Assert.NotEqual(a.ProviderRequestId, b.ProviderRequestId);
    }

    [Fact]
    public async Task AfterARestart_AHandleIsReconciledFromTheHistory_WithoutSubmitting()
    {
        var server = new FakeComfyServer { History = ["{}", "history-success.json"] };
        var handle = await server.Client().SubmitAsync(Request(), null);
        var posts = server.Posts("/prompt").Count();

        var restarted = server.Client();
        var running = await restarted.GetStatusAsync(handle);
        var done = await restarted.GetStatusAsync(handle);
        var result = await restarted.GetResultAsync(handle);

        Assert.Equal(GenerationJobState.InProgress, running.State);
        Assert.Equal(GenerationJobState.Completed, done.State);
        Assert.Single(result.Images);
        Assert.Equal(posts, server.Posts("/prompt").Count());
    }

    [Fact]
    public async Task Status_ReportsFailures_AndResultRequiresACompletedJob()
    {
        var server = new FakeComfyServer { History = ["history-error.json"] };
        var client = server.Client();
        var handle = Handle();

        var status = await client.GetStatusAsync(handle);

        Assert.Equal(GenerationJobState.Failed, status.State);
        Assert.Equal("execution_error", status.FailureCode);
        var error = await Assert.ThrowsAsync<ComfyUiException>(() => client.GetResultAsync(handle));
        Assert.Equal(ComfyUiErrorCategory.ExecutionFailed, error.Category);
    }

    [Theory]
    [InlineData("../../etc/passwd", "comfyui")]
    [InlineData("a/b", "comfyui")]
    [InlineData("short", "comfyui")]
    [InlineData("job-id-12345", "fal")]
    [InlineData("job-id-12345", "comfyui")]
    [InlineData("0000abcd-3f6e0bde-9b0b-4c5e-8f77-0c1d2e3f4a5b", "comfyui")]
    public async Task Handles_ThatAreNotOurs_AreRefusedBeforeAnyRequest(string id, string provider)
    {
        var server = new FakeComfyServer();
        var client = server.Client();
        var handle = new GenerationJobHandle(id, provider);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetStatusAsync(handle));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CancelAsync(handle));
        Assert.Empty(server.Handler.Requests);
    }

    [Fact]
    public async Task Cancel_RemovesAPendingJobFromTheQueue_ByItsId()
    {
        var server = new FakeComfyServer { QueueFor = _ => "{\"queue_running\":[[1,\"other-job-0001\",{},{},[]]],\"queue_pending\":[[2,\"" + Job + "\",{},{},[]]]}" };
        var client = server.Client(policy: Policy(p => p.AllowInterrupt = true));

        var outcome = await client.CancelAsync(Handle());

        Assert.Equal(ComfyUiCancelOutcome.RemovedFromQueue, outcome);
        var post = Assert.Single(server.Posts("/queue"));
        Assert.Equal(Job, (string)JsonNode.Parse(post.Body)!["delete"]![0]!);
        Assert.Empty(server.Posts("/interrupt"));
    }

    [Fact]
    public async Task Cancel_InterruptsOnlyAJobThatIsProvablyRunning_AndOnlyWhenTheHostAllowsIt()
    {
        string RunningQueue(string id) => $"{{\"queue_running\":[[1,\"{id}\",{{}},{{}},[]]],\"queue_pending\":[]}}";
        var handle = Handle();

        var denied = new FakeComfyServer { QueueFor = _ => RunningQueue(Job) };
        Assert.Equal(ComfyUiCancelOutcome.RunningNotInterrupted, await denied.Client().CancelAsync(handle));
        Assert.Empty(denied.Posts("/interrupt"));

        var allowed = new FakeComfyServer { QueueFor = _ => RunningQueue(Job) };
        var outcome = await allowed.Client(policy: Policy(p => p.AllowInterrupt = true)).CancelAsync(handle);
        Assert.Equal(ComfyUiCancelOutcome.Interrupted, outcome);
        Assert.Equal(Job, (string)JsonNode.Parse(Assert.Single(allowed.Posts("/interrupt")).Body)!["prompt_id"]!);
    }

    [Fact]
    public async Task Cancel_NeverInterruptsSomeoneElsesJob()
    {
        // Another job is running; ours is unknown to the queue and to the history.
        var server = new FakeComfyServer { History = ["{}"], QueueFor = _ => "{\"queue_running\":[[1,\"other-job-0001\",{},{},[]]],\"queue_pending\":[]}" };
        var client = server.Client(policy: Policy(p => p.AllowInterrupt = true));

        var outcome = await client.CancelAsync(Handle());

        Assert.Equal(ComfyUiCancelOutcome.NotFound, outcome);
        Assert.Empty(server.Posts("/interrupt"));
        Assert.Empty(server.Posts("/queue"));
    }

    [Fact]
    public async Task Cancel_OfAFinishedJob_DoesNothing()
    {
        var server = new FakeComfyServer { History = ["history-success.json"] };
        var client = server.Client(policy: Policy(p => p.AllowInterrupt = true));

        var outcome = await client.CancelAsync(Handle());

        Assert.Equal(ComfyUiCancelOutcome.AlreadyFinished, outcome);
        Assert.Empty(server.Posts("/interrupt"));
    }

    [Fact]
    public async Task ConcurrencyLimit_RefusesAJobWhenNoSlotIsFree_AndReleasesTheSlotAfterwards()
    {
        var server = new FakeComfyServer();
        var gate = new ComfyUiConcurrencyGate();
        var hostKey = ComfyUiBaseUrl.HostKey(ComfyUiBaseUrl.Parse(BaseUrl));
        var held = await gate.AcquireAsync(hostKey, 1, TimeSpan.FromSeconds(1), CancellationToken.None);

        var busy = server.Client(Options(o => o.TimeoutSeconds = 3), gate: gate, time: new StepTimeProvider(TimeSpan.FromSeconds(10)));
        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => busy.GenerateAsync(Request()));
        Assert.Equal(ComfyUiErrorCategory.QueueFull, failure.Category);
        Assert.Empty(server.Handler.Requests);

        held.Dispose();
        var ok = await server.Client(gate: gate).GenerateAsync(Request());
        Assert.Single(ok.Images);

        // A failed job releases its slot too.
        var failing = new FakeComfyServer { History = ["history-error.json"] };
        await Assert.ThrowsAsync<ComfyUiException>(() => failing.Client(gate: gate).GenerateAsync(Request()));
        await server.Client(gate: gate).GenerateAsync(Request());
    }

    [Fact]
    public async Task Errors_NeverContainTheToken()
    {
        var server = new FakeComfyServer
        {
            Override = r => r.RequestUri!.AbsolutePath == "/prompt"
                ? HttpResponses.Json(HttpStatusCode.Unauthorized, $"{{\"error\":\"token {Token} for a quiet harbor at dawn\"}}")
                : null
        };

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client().GenerateAsync(Request()));

        Assert.DoesNotContain(Token, failure.Message);
        Assert.DoesNotContain(Token, failure.ToString());
    }

    /// <summary>A clock that moves by a fixed step each time it is read, so deadlines pass without waiting.</summary>
    internal sealed class StepTimeProvider(TimeSpan step) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks += step.Ticks;
    }
}
