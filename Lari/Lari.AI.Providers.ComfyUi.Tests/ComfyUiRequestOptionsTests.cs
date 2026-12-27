using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Providers.ComfyUi.Concurrency;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Media;
using Lari.AI.Providers.ComfyUi.Workflow;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiRequestOptionsTests
{
    private const string Other = "other.safetensors";
    private static readonly string PersonaId = "lora:" + new string('a', 64);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ImageGenerationRequest Request() => new("a red cube", []);

    private static ComfyUiHostPolicy TwoCheckpoints()
        => ComfyUiTestSupport.Policy(p => p.AllowedCheckpoints = [ComfyUiTestSupport.Checkpoint, Other]);

    private static JsonNode Node(FakeComfyServer server, string id) => server.LastSubmitBody!["prompt"]![id]!["inputs"]!;

    [Fact]
    public async Task The_model_of_the_request_is_the_checkpoint_that_runs()
    {
        var server = new FakeComfyServer();

        var result = await server.Client(policy: TwoCheckpoints()).GenerateAsync(Request() with { ModelId = Other }, Token);

        Assert.Equal(Other, (string)Node(server, "4")["ckpt_name"]!);
        Assert.Equal(Other, result.ModelId);
    }

    [Fact]
    public async Task A_model_the_host_does_not_allow_is_refused_before_any_request()
    {
        var server = new FakeComfyServer();

        await Assert.ThrowsAsync<ArgumentException>(() => server.Client().GenerateAsync(Request() with { ModelId = Other }, Token));

        Assert.Empty(server.Handler.Requests);
    }

    [Fact]
    public async Task A_workflow_with_a_fixed_model_refuses_another_model()
    {
        var server = new FakeComfyServer();
        var options = ComfyUiTestSupport.Options(o => o.WorkflowTemplate =
            o.WorkflowTemplate.Replace("{{checkpoint}}", ComfyUiTestSupport.Checkpoint, StringComparison.Ordinal));

        await Assert.ThrowsAsync<ArgumentException>(() => server.Client(options, TwoCheckpoints())
            .GenerateAsync(Request() with { ModelId = Other }, Token));
        var same = await server.Client(options).GenerateAsync(Request() with { ModelId = ComfyUiTestSupport.Checkpoint }, Token);

        Assert.Equal(ComfyUiTestSupport.Checkpoint, same.ModelId);
    }

    private static ComfyUiOptions Profiled() => ComfyUiTestSupport.Options(o => o.Profiles =
        """{"rascunho":{"steps":8,"width":768,"height":768},"final":{"steps":30,"cfg":5.5,"sampler":"dpmpp_2m","checkpoint":"other.safetensors"}}""");

    [Fact]
    public async Task The_quality_of_the_request_selects_a_profile()
    {
        var server = new FakeComfyServer();
        var client = server.Client(Profiled(), TwoCheckpoints());

        await client.GenerateAsync(Request() with { Quality = "Rascunho" }, Token);
        Assert.Equal(8, (int)Node(server, "3")["steps"]!);
        Assert.Equal(768, (int)Node(server, "5")["width"]!);

        var final = await client.GenerateAsync(Request() with { Quality = "final" }, Token);
        Assert.Equal(30, (int)Node(server, "3")["steps"]!);
        Assert.Equal(5.5, (double)Node(server, "3")["cfg"]!);
        Assert.Equal("dpmpp_2m", (string)Node(server, "3")["sampler_name"]!);
        Assert.Equal(Other, final.ModelId);
    }

    [Fact]
    public async Task A_quality_with_no_profile_is_refused_and_one_without_profiles_is_reported()
    {
        var server = new FakeComfyServer();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => server.Client(Profiled(), TwoCheckpoints())
            .GenerateAsync(Request() with { Quality = "ultra" }, Token));
        Assert.Contains("rascunho", error.Message);
        Assert.Empty(server.Handler.Requests);

        var plain = await server.Client().GenerateAsync(Request() with { Quality = "high" }, Token);
        Assert.Contains(plain.Warnings, w => w.Contains("quality", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_profile_with_an_unknown_setting_is_refused_when_the_client_is_built()
    {
        var options = ComfyUiTestSupport.Options(o => o.Profiles = """{"rascunho":{"stpes":8}}""");

        var error = Assert.Throws<ComfyUiException>(() => new FakeComfyServer().Client(options));

        Assert.Equal(ComfyUiErrorCategory.InvalidWorkflow, error.Category);
    }

    [Fact]
    public async Task Steps_cfg_and_sampler_of_the_request_reach_the_workflow()
    {
        var server = new FakeComfyServer();

        var result = await server.Client().GenerateAsync(Request() with { Steps = 12, Cfg = 3.5, Sampler = "heun" }, Token);

        Assert.Equal(12, (int)Node(server, "3")["steps"]!);
        Assert.Equal(3.5, (double)Node(server, "3")["cfg"]!);
        Assert.Equal("heun", (string)Node(server, "3")["sampler_name"]!);
        Assert.Equal(12, result.Images[0].Parameters!.Steps);
    }

    [Theory]
    [InlineData(151, null, null)]
    [InlineData(0, null, null)]
    [InlineData(41, null, null)]
    [InlineData(null, 31.0, null)]
    [InlineData(null, double.NaN, null)]
    [InlineData(null, null, "bad sampler")]
    public async Task Parameters_beyond_the_host_ceilings_are_refused_before_any_request(int? steps, double? cfg, string? sampler)
    {
        var server = new FakeComfyServer();
        var policy = ComfyUiTestSupport.Policy(p => p.MaxTotalSteps = 40);

        await Assert.ThrowsAsync<ArgumentException>(() => server.Client(policy: policy)
            .GenerateAsync(Request() with { Steps = steps, Cfg = cfg, Sampler = sampler }, Token));

        Assert.Empty(server.Handler.Requests);
    }

    [Fact]
    public async Task A_parameter_the_workflow_has_no_place_for_is_refused()
    {
        var server = new FakeComfyServer();
        var options = ComfyUiTestSupport.Options(o => o.WorkflowTemplate =
            o.WorkflowTemplate.Replace("\"{{steps}}\"", "20", StringComparison.Ordinal));

        await Assert.ThrowsAsync<ArgumentException>(() => server.Client(options).GenerateAsync(Request() with { Steps = 12 }, Token));

        Assert.Empty(server.Handler.Requests);
    }

    private static HttpResponseMessage TimedHistory(HttpRequestMessage request)
    {
        var id = request.RequestUri!.Segments[^1];
        var history = JsonNode.Parse(FixtureFile.ReadText("history-success.json").Replace("__ID__", id))!;
        history[id]!["status"] = JsonNode.Parse(
            """{"status_str":"success","completed":true,"messages":[["execution_start",{"timestamp":1000000}],["execution_success",{"timestamp":1012500}]]}""");
        return HttpResponses.Json(HttpStatusCode.OK, history.ToJsonString());
    }

    [Fact]
    public async Task The_execution_time_of_the_job_is_read_from_the_history()
    {
        var server = new FakeComfyServer
        {
            Override = r => r.RequestUri!.AbsolutePath.StartsWith("/history/", StringComparison.Ordinal) ? TimedHistory(r) : null
        };

        var result = await server.Client().GenerateAsync(Request(), Token);

        Assert.Equal(TimeSpan.FromSeconds(12.5), result.ComputeDuration);
        Assert.Equal(12.5m, GenerationUsageMeasures.ForImages(result).Seconds);
    }

    [Fact]
    public async Task A_completion_event_ends_the_wait_without_waiting_for_the_poll_interval()
    {
        var server = new FakeComfyServer { History = ["{}", "history-success.json"], ListSubmittedJob = true };
        using var socket = new ScriptedSocket(() => $$$"""{"type":"executing","data":{"node":null,"prompt_id":"{{{server.LastPromptId}}}"}}""");
        Uri? connected = null;
        var client = new ComfyUiImageGenerationClient(
            ComfyUiTestSupport.Options(), ComfyUiTestSupport.Policy(), new HttpClient(server.Handler), new ComfyUiConcurrencyGate(), null,
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token), () => 1,
            (uri, _) =>
            {
                connected = uri;
                return Task.FromResult<WebSocket>(socket);
            });

        var result = await client.GenerateAsync(Request(), Token);

        Assert.Single(result.Images);
        Assert.Equal("ws", connected!.Scheme);
        Assert.StartsWith("?clientId=lari-", connected.Query);
    }

    [Fact]
    public async Task An_event_socket_that_cannot_be_opened_leaves_the_job_to_polling()
    {
        var server = new FakeComfyServer { History = ["{}", "history-success.json"], ListSubmittedJob = true };
        var client = new ComfyUiImageGenerationClient(
            ComfyUiTestSupport.Options(), ComfyUiTestSupport.Policy(), new HttpClient(server.Handler), new ComfyUiConcurrencyGate(), null,
            (_, _) => Task.CompletedTask, () => 1, (_, _) => Task.FromException<WebSocket>(new WebSocketException("no")));

        Assert.Single((await client.GenerateAsync(Request(), Token)).Images);
    }

    [Fact]
    public async Task The_concurrency_limit_holds_across_replicas_that_share_a_lock_service()
    {
        var locks = new MemoryLocks();
        var first = new ComfyUiConcurrencyGate(locks);
        var second = new ComfyUiConcurrencyGate(locks);
        var held = await first.AcquireAsync("host", 1, TimeSpan.FromSeconds(5), Token);

        var full = await Assert.ThrowsAsync<ComfyUiException>(() => second.AcquireAsync("host", 1, TimeSpan.FromMilliseconds(250), Token));
        Assert.Equal(ComfyUiErrorCategory.QueueFull, full.Category);

        held.Dispose();
        using var next = await second.AcquireAsync("host", 1, TimeSpan.FromSeconds(5), Token);
        Assert.Single(locks.Held);
    }

    private static string WithExistingLora()
    {
        var graph = JsonNode.Parse(FixtureFile.ReadText("workflow-sdxl.json"))!.AsObject();
        graph["10"] = JsonNode.Parse(
            """{"class_type":"LoraLoader","inputs":{"lora_name":"style.safetensors","strength_model":0.5,"strength_clip":0.5,"model":["4",0],"clip":["4",1]}}""");
        graph["3"]!["inputs"]!["model"] = JsonNode.Parse("""["10",0]""");
        graph["6"]!["inputs"]!["clip"] = JsonNode.Parse("""["10",1]""");
        graph["7"]!["inputs"]!["clip"] = JsonNode.Parse("""["10",1]""");
        return graph.ToJsonString();
    }

    private static FakeComfyServer LoraServer(string listed) => new()
    {
        Override = r => r.RequestUri!.AbsolutePath == "/object_info/LoraLoader"
            ? HttpResponses.Json(HttpStatusCode.OK, "{\"LoraLoader\":{\"input\":{\"required\":{\"lora_name\":[[\"" + listed + "\"]]}}}}")
            : null
    };

    [Fact]
    public async Task A_persona_adapter_is_chained_in_front_of_the_loras_of_the_workflow()
    {
        var server = LoraServer($"lari/{new string('a', 64)}.safetensors");
        var options = ComfyUiTestSupport.Options(o => o.WorkflowTemplate = WithExistingLora());
        var policy = ComfyUiTestSupport.Policy(p => p.AllowedLoras = ["style.safetensors"]);

        await server.Client(options, policy).GenerateAsync(Request() with { ModelAdapters = [new ImageModelAdapter(PersonaId)] }, Token);

        Assert.Equal("11", (string)Node(server, "10")["model"]![0]!);
        Assert.Equal("11", (string)Node(server, "10")["clip"]![0]!);
        Assert.Equal("4", (string)Node(server, "11")["model"]![0]!);
        Assert.Equal("10", (string)Node(server, "3")["model"]![0]!);
    }

    [Fact]
    public async Task A_persona_adapter_the_server_does_not_list_is_refused_before_the_job_is_queued()
    {
        var server = LoraServer("something-else.safetensors");

        var error = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client()
            .GenerateAsync(Request() with { ModelAdapters = [new ImageModelAdapter(PersonaId)] }, Token));

        Assert.Contains("not on the ComfyUI server", error.Message);
        Assert.Empty(server.Posts("/prompt"));
    }

    [Fact]
    public async Task A_host_can_say_which_other_inputs_a_marker_may_fill()
    {
        var graph = JsonNode.Parse(FixtureFile.ReadText("workflow-sdxl.json"))!.AsObject();
        graph["20"] = JsonNode.Parse("""{"class_type":"PrimitiveInt","inputs":{"value":"{{steps}}"}}""");
        graph["3"]!["inputs"]!["steps"] = JsonNode.Parse("""["20",0]""");
        var options = ComfyUiTestSupport.Options(o => o.WorkflowTemplate = graph.ToJsonString());
        var policy = ComfyUiTestSupport.Policy(p => p.AllowedClassTypes = [.. p.AllowedClassTypes, "PrimitiveInt"]);
        Assert.Throws<ComfyUiException>(() => new FakeComfyServer().Client(options, policy));

        policy.PlaceholderTargets = new Dictionary<string, IReadOnlyList<string>> { ["steps"] = ["PrimitiveInt.value"] };
        var server = new FakeComfyServer();
        await server.Client(options, policy).GenerateAsync(Request() with { Steps = 9 }, Token);

        Assert.Equal(9, (int)Node(server, "20")["value"]!);
    }

    [Theory]
    [InlineData("sdxl-text-to-image.json")]
    [InlineData("sdxl-image-to-image.json")]
    [InlineData("sdxl-inpaint.json")]
    [InlineData("sdxl-two-references.json")]
    [InlineData("flux2-klein-text-to-image.json")]
    public void The_example_workflows_of_the_documentation_are_accepted(string name)
    {
        var policy = ComfyUiTestSupport.Policy(p =>
        {
            p.AllowClassTypePreset(ComfyUiHostPolicy.ImageEditingPreset);
            p.AllowClassTypePreset(ComfyUiHostPolicy.Flux2UnetPreset);
            p.AllowedDiffusionModels = ["flux-2-klein-4b.safetensors"];
            p.AllowedTextEncoders = ["qwen_3_4b.safetensors"];
            p.AllowedVaes = ["flux2-vae.safetensors"];
        });

        var template = ComfyUiWorkflowTemplate.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Examples", name)), policy);

        Assert.True(template.Uses("prompt"));
    }

    private static string Example(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Examples", name));

    private static ComfyUiOptions Editing() => ComfyUiTestSupport.Options(o =>
    {
        o.ImageToImageWorkflowTemplate = Example("sdxl-image-to-image.json");
        o.MultiReferenceWorkflowTemplate = Example("sdxl-two-references.json");
        o.InpaintWorkflowTemplate = Example("sdxl-inpaint.json");
    });

    private static ComfyUiHostPolicy EditingPolicy() => ComfyUiTestSupport.Policy(p => p.AllowClassTypePreset(ComfyUiHostPolicy.ImageEditingPreset));

    private static FakeComfyServer UploadServer() => new()
    {
        Override = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.StartsWith("/lari/references/", StringComparison.Ordinal)
            ? HttpResponses.Json(HttpStatusCode.OK, $$"""{"name":"lari_ref_{{r.RequestUri.Segments[^1]}}.png","subfolder":"","type":"input"}""")
            : null
    };

    private static ReferenceAsset Reference() => new("ref", "image/png", Content: FixtureFile.ReadBytes("output.png"));

    private static int Uploads(FakeComfyServer server) => server.Handler.Requests
        .Count(r => r.Method == HttpMethod.Post && r.Uri!.AbsolutePath.StartsWith("/lari/references/", StringComparison.Ordinal));

    private static int Deletes(FakeComfyServer server) => server.Handler.Requests
        .Count(r => r.Method == HttpMethod.Delete && r.Uri!.AbsolutePath.StartsWith("/lari/references/", StringComparison.Ordinal));

    [Fact]
    public async Task Two_references_are_uploaded_placed_in_the_workflow_and_deleted()
    {
        var server = UploadServer();

        await server.Client(Editing(), EditingPolicy()).GenerateAsync(new ImageGenerationRequest("mix", [Reference(), Reference()]), Token);

        Assert.Equal(2, Uploads(server));
        Assert.Equal(2, Deletes(server));
        Assert.NotEqual((string)Node(server, "4")["image"]!, (string)Node(server, "10")["image"]!);
    }

    [Fact]
    public async Task A_masked_edit_uses_the_inpaint_workflow()
    {
        var server = UploadServer();
        var image = FixtureFile.ReadBytes("output.png");

        await server.Client(Editing(), EditingPolicy()).EditAsync(
            new ImageEditRequest("a hat", image, "image/png", Convert.ToBase64String(image)), Token);

        Assert.Equal(2, Uploads(server));
        Assert.Equal(2, Deletes(server));
        Assert.StartsWith("lari_ref_", (string)Node(server, "10")["image"]!);
    }

    [Fact]
    public async Task Several_images_can_be_made_from_one_reference()
    {
        var server = UploadServer();

        var result = await server.Client(Editing(), EditingPolicy())
            .GenerateAsync(new ImageGenerationRequest("vary", [Reference()], Count: 2), Token);

        Assert.Equal(2, result.Images.Count);
        Assert.Equal(2, server.Posts("/prompt").Count());
    }

    private sealed class ScriptedSocket(Func<string> message) : WebSocket
    {
        private bool _sent;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            // The event of a job is sent only once the job was submitted.
            while (_sent || message().Contains("\"prompt_id\":\"\"", StringComparison.Ordinal))
            {
                await Task.Delay(10, cancellationToken);
            }

            _sent = true;
            var bytes = Encoding.UTF8.GetBytes(message());
            bytes.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }
    }

    private sealed class MemoryLocks : IDistributedLockService
    {
        public HashSet<string> Held { get; } = [];

        public Task<IDistributedLockHandle?> AcquireLockAsync(string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
        {
            lock (Held)
            {
                return Task.FromResult<IDistributedLockHandle?>(Held.Add(resourceKey) ? new Lease(this, resourceKey) : null);
            }
        }

        private sealed class Lease(MemoryLocks owner, string key) : IDistributedLockHandle
        {
            public string ResourceKey => key;
            public string OwnerToken => key;
            public TimeSpan Expiry => TimeSpan.FromMinutes(1);
            public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public Task ReleaseAsync(CancellationToken cancellationToken = default)
            {
                Dispose();
                return Task.CompletedTask;
            }

            public void Dispose()
            {
                lock (owner.Held)
                {
                    owner.Held.Remove(key);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
