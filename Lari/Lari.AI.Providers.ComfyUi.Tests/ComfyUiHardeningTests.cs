using System.Net;
using System.Text.Json.Nodes;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ComfyUi.Concurrency;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Http;
using Lari.AI.Providers.ComfyUi.Media;
using Lari.AI.Providers.ComfyUi.Workflow;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.ComfyUi.Tests.ComfyUiTestSupport;

namespace Lari.AI.Providers.ComfyUi.Tests;

/// <summary>Budgets, host policy ceilings, atomic submit, scoped ids, deadlines and address filtering.</summary>
public sealed class ComfyUiHardeningTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ImageGenerationRequest Request(int count = 1) => new("a quiet harbor at dawn", [], null, count);

    private static JsonObject Workflow() => JsonNode.Parse(FixtureFile.ReadText("workflow-sdxl.json"))!.AsObject();

    private static JsonNode Clone(JsonNode node) => JsonNode.Parse(node.ToJsonString())!;

    private static ComfyUiWorkflowTemplate Parse(JsonObject workflow, ComfyUiHostPolicy? policy = null)
        => ComfyUiWorkflowTemplate.Parse(workflow.ToJsonString(), policy ?? Policy());

    private static ComfyUiRenderValues Values(int width = 1024, int height = 1024, int steps = 20, int count = 1)
        => new("a prompt", string.Empty, 1, width, height, Checkpoint, count, steps, 7, "euler");

    // ---- template budgets -------------------------------------------------------------------------------

    [Fact]
    public void Parse_RefusesALiteralLatentSizeAboveTheHostPixelLimit()
    {
        var workflow = Workflow();
        workflow["5"]!["inputs"]!["width"] = 4096;
        workflow["5"]!["inputs"]!["height"] = 4096;

        var failure = Assert.Throws<ComfyUiException>(() => Parse(workflow));

        Assert.Equal(ComfyUiErrorCategory.InvalidWorkflow, failure.Category);
        Assert.Contains("pixels", failure.Message);
    }

    [Fact]
    public void Render_BoundsTheProductOfASubstitutedSideAndALiteralSide()
    {
        var workflow = Workflow();
        workflow["5"]!["inputs"]!["height"] = 4096;
        var template = Parse(workflow);

        Assert.Throws<ComfyUiException>(() => template.Render(Values(width: 1024), Policy()));
        template.Render(Values(width: 512), Policy());
    }

    [Fact]
    public void Parse_BoundsTheSumOfLiteralPixelsAcrossLatentNodes()
    {
        var workflow = Workflow();
        workflow["5"]!["inputs"]!["width"] = 1024;
        workflow["5"]!["inputs"]!["height"] = 1024;
        workflow["5"]!["inputs"]!["batch_size"] = 4;
        workflow["50"] = Clone(workflow["5"]!);
        workflow["51"] = Clone(workflow["5"]!);

        // 3 nodes x 1 MP x 4 = 12.6 MP > 2 MP x 4 images.
        Assert.Throws<ComfyUiException>(() => Parse(workflow));
    }

    [Fact]
    public void Parse_BoundsTheNumberOfSamplerSaveAndLatentNodes()
    {
        var samplers = Workflow();
        for (var i = 0; i < 4; i++)
        {
            samplers[$"3{i}"] = Clone(samplers["3"]!);
        }

        Assert.Equal(ComfyUiErrorCategory.InvalidWorkflow, Assert.Throws<ComfyUiException>(() => Parse(samplers)).Category);
        Parse(samplers, Policy(p => p.MaxSamplerNodes = 8));

        var saves = Workflow();
        for (var i = 0; i < 4; i++)
        {
            saves[$"9{i}"] = Clone(saves["9"]!);
        }

        Assert.Throws<ComfyUiException>(() => Parse(saves));

        var latents = Workflow();
        for (var i = 0; i < 4; i++)
        {
            latents[$"5{i}"] = Clone(latents["5"]!);
        }

        Assert.Throws<ComfyUiException>(() => Parse(latents));
    }

    [Fact]
    public void Parse_BoundsTheTotalStepsOfLiteralSamplers_AndRenderBoundsSubstitutedOnes()
    {
        var workflow = Workflow();
        workflow["3"]!["inputs"]!["steps"] = 150;
        workflow["30"] = Clone(workflow["3"]!);
        workflow["31"] = Clone(workflow["3"]!);

        // 450 steps > 300.
        Assert.Throws<ComfyUiException>(() => Parse(workflow));
        Parse(workflow, Policy(p => p.MaxTotalSteps = 450));

        var rendered = Workflow();
        rendered["30"] = Clone(rendered["3"]!);
        var template = Parse(rendered, Policy(p => p.MaxTotalSteps = 100));
        Assert.Throws<ComfyUiException>(() => template.Render(Values(steps: 60), Policy(p => p.MaxTotalSteps = 100)));
        template.Render(Values(steps: 50), Policy(p => p.MaxTotalSteps = 100));
    }

    // ---- host policy ceilings and the host semaphore ----------------------------------------------------

    [Fact]
    public void BuildOptions_ClampsTenantValuesToTheHostPolicyCeilings()
    {
        var policy = new ComfyUiHostPolicy { MaxTimeoutSeconds = 60, MaxQueueDepth = 3, MaxDownloadBytes = 1000, MaxConcurrency = 2 };
        var config = new Dictionary<string, string>
        {
            ["BaseUrl"] = BaseUrl,
            ["WorkflowTemplate"] = "{}",
            ["TimeoutSeconds"] = "900",
            ["MaxQueueDepth"] = "50",
            ["MaxDownloadBytes"] = "99999",
            ["MaxConcurrency"] = "8"
        };

        var options = ComfyUiImageGenerationClientFactory.BuildOptions(config, policy);

        Assert.Equal(60, options.TimeoutSeconds);
        Assert.Equal(3, options.MaxQueueDepth);
        Assert.Equal(1000, options.MaxDownloadBytes);
        Assert.Equal(2, options.MaxConcurrency);
    }

    [Fact]
    public async Task HostSemaphoreSize_ComesFromThePolicy_NotFromTheFirstTenantClient()
    {
        var gate = new ComfyUiConcurrencyGate();
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var first = new FakeComfyServer
        {
            ListSubmittedJob = true,
            Override = r =>
            {
                if (r.RequestUri!.AbsolutePath == "/prompt")
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }

                return null;
            }
        };
        var policy = Policy(p => p.MaxConcurrency = 1);
        var greedyTenant = Options(o => { o.MaxConcurrency = 8; o.Scope = "tenant:a"; });
        var running = Task.Run(() => first.Client(greedyTenant, policy, gate).GenerateAsync(Request()), Ct);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), Ct));

        var second = new FakeComfyServer();
        var other = second.Client(
            Options(o => { o.MaxConcurrency = 8; o.Scope = "tenant:b"; o.TimeoutSeconds = 3; }),
            policy,
            gate,
            time: new ComfyUiImageGenerationClientTests.StepTimeProvider(TimeSpan.FromSeconds(10)));
        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => other.GenerateAsync(Request()));

        Assert.Equal(ComfyUiErrorCategory.QueueFull, failure.Category);
        Assert.Empty(second.Handler.Requests);
        release.Set();
        await running;
    }

    [Fact]
    public async Task ATenantLimit_OnlyNarrowsTheHostLimit()
    {
        var gate = new ComfyUiConcurrencyGate();
        var hostKey = ComfyUiBaseUrl.HostKey(ComfyUiBaseUrl.Parse(BaseUrl));
        using var held = await gate.AcquireAsync(hostKey, 4, "tenant:a", 1, TimeSpan.FromSeconds(1), Ct);

        // The same tenant is at its own limit even though the host has room.
        await Assert.ThrowsAsync<ComfyUiException>(
            () => gate.AcquireAsync(hostKey, 4, "tenant:a", 1, TimeSpan.FromMilliseconds(20), Ct));
        using var otherTenant = await gate.AcquireAsync(hostKey, 4, "tenant:b", 1, TimeSpan.FromSeconds(1), Ct);
    }

    // ---- M3: submit goes through the gate and is atomic per prompt id ---------------------------------------

    [Fact]
    public async Task ConcurrentSubmitsWithTheSameKey_PostOnlyOnce()
    {
        var gate = new ComfyUiConcurrencyGate();
        var server = new FakeComfyServer
        {
            History = ["{}"],
            ListSubmittedJob = true,
            Override = r =>
            {
                if (r.RequestUri!.AbsolutePath == "/prompt")
                {
                    Thread.Sleep(150);
                }

                return null;
            }
        };
        var policy = Policy(p => p.MaxConcurrency = 8);

        var handles = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(
            () => server.Client(Options(o => o.MaxConcurrency = 8), policy, gate).SubmitAsync(Request(), "same-key"), Ct)));

        Assert.Single(server.Posts("/prompt"));
        Assert.Single(handles.Select(h => h.ProviderRequestId).Distinct());
    }

    [Fact]
    public async Task Submit_GoesThroughTheConcurrencyGate()
    {
        var gate = new ComfyUiConcurrencyGate();
        var hostKey = ComfyUiBaseUrl.HostKey(ComfyUiBaseUrl.Parse(BaseUrl));
        using var held = await gate.AcquireAsync(hostKey, 1, TimeSpan.FromSeconds(1), Ct);
        var server = new FakeComfyServer();
        var client = server.Client(
            Options(o => o.TimeoutSeconds = 3),
            Policy(p => p.MaxConcurrency = 1),
            gate,
            new ComfyUiImageGenerationClientTests.StepTimeProvider(TimeSpan.FromSeconds(10)));

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => client.SubmitAsync(Request(), "key-1"));

        Assert.Equal(ComfyUiErrorCategory.QueueFull, failure.Category);
        Assert.Empty(server.Handler.Requests);
    }

    // ---- M4: prompt ids are scoped ---------------------------------------------------------------------------

    [Fact]
    public async Task PromptIds_AreDerivedPerScope_AndAScopeRefusesAnotherScopesHandle()
    {
        var server = new FakeComfyServer { History = ["{}"] };
        var a = server.Client(Options(o => o.Scope = "tenant:a"));
        var a2 = server.Client(Options(o => o.Scope = "tenant:a"));
        var b = server.Client(Options(o => o.Scope = "tenant:b"));

        var fromA = await a.SubmitAsync(Request(), "shared-key");
        var again = await a2.SubmitAsync(Request(), "shared-key");
        var fromB = await b.SubmitAsync(Request(), "shared-key");

        Assert.Equal(fromA.ProviderRequestId, again.ProviderRequestId);
        Assert.NotEqual(fromA.ProviderRequestId, fromB.ProviderRequestId);
        var before = server.Handler.Requests.Count;
        await Assert.ThrowsAsync<ArgumentException>(() => b.GetStatusAsync(fromA));
        await Assert.ThrowsAsync<ArgumentException>(() => b.GetResultAsync(fromA));
        await Assert.ThrowsAsync<ArgumentException>(() => b.CancelAsync(fromA));
        Assert.Equal(before, server.Handler.Requests.Count);
        await a.GetStatusAsync(fromA);
    }

    [Fact]
    public void TheFactory_ScopesByTenant_OrByCredentialsWhenNoTenantIsSupplied()
    {
        var baseConfig = new Dictionary<string, string> { ["BaseUrl"] = BaseUrl, ["WorkflowTemplate"] = "{}", ["AuthToken"] = "t1" };
        var tenantA = new Dictionary<string, string>(baseConfig) { ["TenantId"] = "a" };
        var tenantB = new Dictionary<string, string>(baseConfig) { ["TenantId"] = "b" };
        var otherToken = new Dictionary<string, string>(baseConfig) { ["AuthToken"] = "t2" };

        Assert.NotEqual(ComfyUiImageGenerationClientFactory.ResolveScope(tenantA), ComfyUiImageGenerationClientFactory.ResolveScope(tenantB));
        Assert.NotEqual(ComfyUiImageGenerationClientFactory.ResolveScope(baseConfig), ComfyUiImageGenerationClientFactory.ResolveScope(otherToken));
        Assert.Equal(ComfyUiImageGenerationClientFactory.ResolveScope(baseConfig), ComfyUiImageGenerationClientFactory.ResolveScope(new Dictionary<string, string>(baseConfig)));
    }

    // ---- L1: interrupt only a sole running job, re-checked -------------------------------------------------

    [Fact]
    public async Task Cancel_DoesNotInterrupt_WhenAnotherJobIsRunningToo()
    {
        var server = new FakeComfyServer
        {
            QueueFor = _ => $"{{\"queue_running\":[[1,\"{Job}\",{{}},{{}},[]],[2,\"other-job-0001\",{{}},{{}},[]]],\"queue_pending\":[]}}"
        };
        var client = server.Client(policy: Policy(p => p.AllowInterrupt = true));

        var outcome = await client.CancelAsync(Handle(), Ct);

        Assert.Equal(ComfyUiCancelOutcome.RunningNotInterrupted, outcome);
        Assert.Empty(server.Posts("/interrupt"));
    }

    [Fact]
    public async Task Cancel_ReChecksTheQueueRightBeforeInterrupting()
    {
        var reads = 0;
        var server = new FakeComfyServer
        {
            QueueFor = _ => Interlocked.Increment(ref reads) == 1
                ? $"{{\"queue_running\":[[1,\"{Job}\",{{}},{{}},[]]],\"queue_pending\":[]}}"
                : $"{{\"queue_running\":[[1,\"{Job}\",{{}},{{}},[]],[2,\"other-job-0001\",{{}},{{}},[]]],\"queue_pending\":[]}}"
        };
        var client = server.Client(policy: Policy(p => p.AllowInterrupt = true));

        var outcome = await client.CancelAsync(Handle(), Ct);

        Assert.Equal(ComfyUiCancelOutcome.RunningNotInterrupted, outcome);
        Assert.Equal(2, reads);
        Assert.Empty(server.Posts("/interrupt"));
    }

    // ---- L2: total deadline, remote cancel, lost jobs -------------------------------------------------------

    private sealed class ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Calls)
            {
                Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            }

            return await respond(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Deadline_CoversTheWholeCall_AndCancelsTheRemoteJobBeforeReleasingTheSlot()
    {
        string? promptId = null;
        var handler = new ScriptedHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/prompt")
            {
                promptId = (string)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["prompt_id"]!;
                return HttpResponses.Json(HttpStatusCode.OK, $"{{\"prompt_id\":\"{promptId}\"}}");
            }

            if (path.StartsWith("/history/", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            if (path == "/queue" && request.Method == HttpMethod.Get)
            {
                return HttpResponses.Json(
                    HttpStatusCode.OK,
                    promptId is null
                        ? "{\"queue_running\":[],\"queue_pending\":[]}"
                        : $"{{\"queue_running\":[],\"queue_pending\":[[2,\"{promptId}\",{{}},{{}},[]]]}}");
            }

            return HttpResponses.Json(HttpStatusCode.OK, "{}");
        });
        var gate = new ComfyUiConcurrencyGate();
        var client = new ComfyUiImageGenerationClient(
            Options(o => { o.TimeoutSeconds = 1; o.RequestTimeoutSeconds = 30; }),
            Policy(),
            new HttpClient(handler),
            gate,
            null,
            (_, _) => Task.CompletedTask,
            () => 1);

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => client.GenerateAsync(Request(), Ct));

        Assert.Equal(ComfyUiErrorCategory.Timeout, failure.Category);
        Assert.True(failure.IsOutcomeUnknown);
        Assert.Equal(promptId, failure.Handle!.ProviderRequestId);
        Assert.Contains("POST /queue", handler.Calls);

        // The slot is free again.
        var hostKey = ComfyUiBaseUrl.HostKey(ComfyUiBaseUrl.Parse(BaseUrl));
        using var slot = await gate.AcquireAsync(hostKey, 1, TimeSpan.Zero, Ct);
    }

    private static string TwoStageTemplate(int side)
        => FixtureFile.ReadText("workflow-sdxl.json").Replace(
            "\"9\": {",
            $$"""
            "10": { "class_type": "ImageScale", "inputs": { "image": ["8", 0], "upscale_method": "lanczos", "width": {{side}}, "height": {{side}}, "crop": "disabled" } },
            "9": {
            """);

    [Fact]
    public void FinalSize_HasItsOwnCeiling_SoATwoStageUpscaleFitsTheDefaults()
    {
        var policy = Policy();

        _ = ComfyUiWorkflowTemplate.Parse(TwoStageTemplate(2048), policy);

        var tooBig = Assert.ThrowsAny<Exception>(() => ComfyUiWorkflowTemplate.Parse(TwoStageTemplate(3072), policy));
        Assert.Contains("MaxFinalPixels", tooBig.Message);
        Assert.Contains("node '10' (ImageScale)", tooBig.Message);
    }

    [Fact]
    public void FinalSize_FollowsTheConfiguredFinalCeiling()
    {
        var policy = Policy(p => p.MaxFinalPixels = 1_048_576);

        Assert.ThrowsAny<Exception>(() => ComfyUiWorkflowTemplate.Parse(TwoStageTemplate(2048), policy));
        _ = ComfyUiWorkflowTemplate.Parse(TwoStageTemplate(1024), policy);
    }

    [Fact]
    public void SizeChecks_FollowTheConfiguredMultiple_AndNameTheSettingThatChangesTheLimit()
    {
        var policy = Policy();
        policy.SideMultiple = 16;

        ComfyUiWorkflowTemplate.ValidateSize(1024, 1024, policy);
        var grid = Assert.ThrowsAny<Exception>(() => ComfyUiWorkflowTemplate.ValidateSize(1032, 1024, policy, "node '7'"));
        Assert.Contains("multiples of 16", grid.Message);
        Assert.Contains("node '7'", grid.Message);

        var big = Assert.ThrowsAny<Exception>(() => ComfyUiWorkflowTemplate.ValidateSize(2048, 2048, policy, "node '9'"));
        Assert.Contains("MaxPixels", big.Message);
        Assert.Contains("node '9'", big.Message);
    }

    [Fact]
    public async Task TheWaitForASlot_DoesNotUseUpTheRunDeadline()
    {
        var server = new FakeComfyServer();
        var gate = new ComfyUiConcurrencyGate();
        var time = new ComfyUiImageGenerationClientTests.ManualTimeProvider();
        var client = server.Client(Options(o => { o.TimeoutSeconds = 5; o.QueueWaitSeconds = 600; }), gate: gate, time: time);
        var hostKey = ComfyUiBaseUrl.HostKey(ComfyUiBaseUrl.Parse(BaseUrl));
        var held = await gate.AcquireAsync(hostKey, 1, TimeSpan.Zero, Ct);

        var pending = client.GenerateAsync(Request(), Ct);
        await Task.Delay(100, Ct);
        time.Advance(TimeSpan.FromSeconds(100));
        held.Dispose();

        var result = await pending;
        Assert.Single(result.Images);
    }

    [Fact]
    public async Task Generate_WhenTheJobIsInNeitherTheQueueNorTheHistory_FailsAsLostInsteadOfPolling()
    {
        var server = new FakeComfyServer { History = ["{}"] };
        var delays = 0;
        var client = server.Client(delay: (_, _) => { delays++; return Task.CompletedTask; });

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => client.GenerateAsync(Request(), Ct));

        Assert.Equal(ComfyUiErrorCategory.JobLost, failure.Category);
        Assert.False(failure.IsTransient);
        Assert.NotNull(failure.Handle);
        Assert.Equal(2, server.HistoryCalls);
        Assert.True(delays <= 1);
    }

    [Fact]
    public async Task Generate_ToleratesOneObservationOfAJobThatIsBetweenQueueAndHistory()
    {
        // One poll finds the job in neither place (the moment between the end of the run and the history write).
        var server = new FakeComfyServer { History = ["{}", "history-success.json"] };

        var result = await server.Client().GenerateAsync(Request(), Ct);

        Assert.Single(result.Images);
    }

    // ---- L3: the public constructor enforces the allowlist -------------------------------------------------

    [Fact]
    public void ThePublicConstructor_RefusesABaseUrlThatIsNotOnTheHostAllowlist()
    {
        var policy = Policy();
        Assert.Empty(policy.AllowedBaseUrls);

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(
            () => new ComfyUiImageGenerationClient(Options(), policy, new HttpClient(new FakeComfyServer().Handler)));

        policy.AllowedBaseUrls = [BaseUrl];
        var client = new ComfyUiImageGenerationClient(Options(), policy, new HttpClient(new FakeComfyServer().Handler));
        Assert.NotNull(client);
    }

    // ---- L4: address filtering -------------------------------------------------------------------------------

    [Theory]
    [InlineData("http://100.100.100.200")]
    [InlineData("https://100.100.100.200")]
    [InlineData("http://100.64.0.1:8188")]
    [InlineData("https://100.127.255.254")]
    [InlineData("http://[::ffff:169.254.169.254]:8188")]
    [InlineData("https://[::ffff:100.100.100.200]")]
    [InlineData("http://[64:ff9b::a9fe:a9fe]")]
    [InlineData("https://[64:ff9b::6464:64c8]")]
    [InlineData("http://[2002:a9fe:a9fe::1]")]
    [InlineData("https://[2002:6464:64c8::1]")]
    [InlineData("http://[::a9fe:a9fe]")]
    [InlineData("http://2852039166")]
    [InlineData("http://[2001:0:4136:e378:8000:63bf:5601:5601]")]
    public void Refuses_MetadataAndCarrierGradeAddresses_AlsoWhenEmbeddedInIPv6(string input)
        => Assert.False(ComfyUiBaseUrl.TryParse(input, out _, out _));

    [Theory]
    [InlineData("http://[::ffff:10.0.0.5]:8188")]
    [InlineData("http://[::ffff:127.0.0.1]:8188")]
    public void StillAccepts_PrivateAddressesInTheirMappedForm(string input)
        => Assert.True(ComfyUiBaseUrl.TryParse(input, out _, out _));

    [Fact]
    public void LocalhostNames_AreAcceptedOnlyWhenTheHostAllowlistNamesThem()
    {
        var policy = Policy(p => p.AllowedBaseUrls = ["http://127.0.0.1:8188"]);

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => ComfyUiImageGenerationClientFactory.EnsureAllowed("http://localhost:8188", policy));
        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => ComfyUiImageGenerationClientFactory.EnsureAllowed("http://foo.localhost:8188", policy));

        policy.AllowedBaseUrls = ["http://localhost:8188"];
        ComfyUiImageGenerationClientFactory.EnsureAllowed("http://LOCALHOST.:8188", policy);
    }

    // ---- L5: redaction before truncation, and of token prefixes --------------------------------------------

    [Fact]
    public void Redact_RemovesTheTokenAndAnyPrefixOfEightOrMoreCharacters()
    {
        const string token = "proxy-token-1234567890";

        Assert.Equal("a [redacted] b", ComfyUiErrorMapper.Redact($"a {token} b", token));
        var cutOff = ComfyUiErrorMapper.Redact("echo proxy-token-12 end", token);
        Assert.DoesNotContain("proxy-token", cutOff);
        Assert.Equal("echo proxy-t end", ComfyUiErrorMapper.Redact("echo proxy-t end", token));
    }

    [Fact]
    public async Task ErrorDetail_NeverKeepsAFragmentOfTheTokenAtTheTruncationPoint()
    {
        var padding = new string('x', 290);
        var body = $"{{\"error\":\"{padding}{Token}\"}}";
        var server = new FakeComfyServer
        {
            Override = r => r.RequestUri!.AbsolutePath == "/prompt" ? HttpResponses.Json(HttpStatusCode.BadRequest, body) : null
        };

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client().GenerateAsync(Request(), Ct));

        Assert.DoesNotContain(Token[..8], failure.Message);
        Assert.DoesNotContain(Token[..8], failure.ToString());
    }

    // ---- L6: fewer images than requested -------------------------------------------------------------------

    [Fact]
    public async Task Generate_FailsClearly_WhenFewerImagesThanRequestedComeBack()
    {
        var server = new FakeComfyServer { History = ["history-success.json"] };

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => server.Client().GenerateAsync(Request(count: 2), Ct));

        Assert.Equal(ComfyUiErrorCategory.InvalidOutput, failure.Category);
        Assert.Contains("1 of the 2", failure.Message);
        Assert.NotNull(failure.Handle);
    }
}
