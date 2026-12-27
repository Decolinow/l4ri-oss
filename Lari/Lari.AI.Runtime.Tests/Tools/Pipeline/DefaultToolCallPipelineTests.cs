using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Pipeline;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Pipeline;

public sealed class DefaultToolCallPipelineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ToolDescriptor Lookup = new(
        "lookup",
        "Looks a thing up.",
        [new ToolParameterDescriptor("id", "The id.", "String", true)]);

    private sealed class RecordingInvoker(Func<ToolInvocationContext, CancellationToken, ValueTask<ToolInvocationResult>>? behaviour = null)
        : IToolInvoker
    {
        public List<ToolInvocationContext> Calls { get; } = [];

        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            lock (Calls)
            {
                Calls.Add(context);
            }

            return behaviour is null
                ? ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ran " + context.ToolName))
                : behaviour(context, cancellationToken);
        }
    }

    private sealed class Harness
    {
        public required RecordingInvoker Invoker { get; init; }
        public required Mock<IToolRegistry> Registry { get; init; }
        public required Mock<ILariAuthorizationService> Authorization { get; init; }
        public required InMemoryRunStepIdempotencyStore Steps { get; init; }
        public required DefaultToolCallPipeline Pipeline { get; init; }
    }

    private static Harness CreateHarness(
        ToolDescriptor? descriptor = null,
        ToolAuthorizationDecision? decision = null,
        RecordingInvoker? invoker = null,
        RuntimeLimits? limits = null,
        IToolOutputMaterializer? materializer = null,
        IToolCallLimiter? limiter = null)
    {
        invoker ??= new RecordingInvoker();
        var registry = new Mock<IToolRegistry>();
        if (descriptor is not null)
        {
            registry
                .Setup(r => r.GetDescriptorAsync(descriptor.Name, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(descriptor);
        }

        var authorization = new Mock<ILariAuthorizationService>();
        authorization
            .Setup(a => a.AuthorizeToolAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decision ?? ToolAuthorizationDecision.Allowed());
        var steps = new InMemoryRunStepIdempotencyStore();
        return new Harness
        {
            Invoker = invoker,
            Registry = registry,
            Authorization = authorization,
            Steps = steps,
            Pipeline = new DefaultToolCallPipeline(
                invoker,
                registry.Object,
                authorization.Object,
                steps,
                materializer ?? new DefaultToolOutputMaterializer(),
                limits ?? RuntimeLimits.Default,
                limiter: limiter)
        };
    }

    private static ToolCallRequest Request(
        string name = "lookup",
        string arguments = """{"id":"1"}""",
        string toolUseId = "call-1",
        ToolCallOrigin origin = ToolCallOrigin.ModelLoop)
        => new(new ToolInvocationContext(toolUseId, name, arguments, AgentRunId.Create(), "tenant-a"), origin);

    [Fact]
    public async Task Prepare_NameNotVisible_ReturnsNotVisibleAndNeverResolves()
    {
        var harness = CreateHarness(Lookup);

        var prepared = await harness.Pipeline.PrepareAsync(
            Request() with { VisibleToolNames = ["other"] }, Ct);

        Assert.Equal(ToolCallStatus.NotVisible, prepared.Status);
        Assert.Equal("tool_not_visible", prepared.Reason);
        Assert.Equal("Tool 'lookup' is not enabled for this run.", prepared.Message);
        harness.Registry.Verify(
            r => r.GetDescriptorAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(harness.Invoker.Calls);
    }

    [Fact]
    public async Task Prepare_UnknownDescriptor_IsNotVisibleWithTheUnavailableReason()
    {
        var harness = CreateHarness();

        var prepared = await harness.Pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.NotVisible, prepared.Status);
        Assert.Equal("tool_descriptor_unavailable", prepared.Reason);
        Assert.Equal("Tool 'lookup' is not registered or not enabled for this run.", prepared.Message);
        Assert.Empty(harness.Invoker.Calls);
    }

    [Fact]
    public async Task Prepare_AgentSnapshotIsTheFallbackForNamesNoRegistryKnows()
    {
        var harness = CreateHarness();
        var agent = AgentDefinitions.CreateDefault("A", "d", tools: [Lookup]);

        var prepared = await harness.Pipeline.PrepareAsync(Request() with { Agent = agent }, Ct);

        Assert.Equal(ToolCallStatus.Ready, prepared.Status);
        Assert.Equal("lookup", prepared.Descriptor!.Name);
    }

    [Fact]
    public async Task Prepare_MissingRequired_ReturnsInvalidArguments()
    {
        var harness = CreateHarness(Lookup);

        var prepared = await harness.Pipeline.PrepareAsync(Request(arguments: "{}"), Ct);

        Assert.Equal(ToolCallStatus.InvalidArguments, prepared.Status);
        Assert.Equal("Schema validation failed: missing required parameter(s) id.", prepared.Message);
        Assert.Equal("missing required parameter(s) id", prepared.Reason);
        Assert.Empty(harness.Invoker.Calls);
    }

    [Fact]
    public async Task Prepare_Denied_ReturnsDeniedWithReason()
    {
        var harness = CreateHarness(Lookup, ToolAuthorizationDecision.Denied("no way"));

        var prepared = await harness.Pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.Denied, prepared.Status);
        Assert.Equal("no way", prepared.Reason);
        Assert.Equal("Authorization denied: no way", prepared.Message);
        Assert.Empty(harness.Invoker.Calls);
    }

    [Fact]
    public async Task Prepare_NeedsApprovalWithoutDecision_ReturnsApprovalRequired()
    {
        var harness = CreateHarness(Lookup with { RequiresApproval = true });

        var prepared = await harness.Pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.ApprovalRequired, prepared.Status);
        Assert.True(prepared.Descriptor!.EffectiveRequiresApproval);
        Assert.Empty(harness.Invoker.Calls);
    }

    [Fact]
    public async Task Prepare_RejectedDecision_ReturnsApprovalRejected()
    {
        var harness = CreateHarness(Lookup with { RequiresApproval = true });

        var prepared = await harness.Pipeline.PrepareAsync(
            Request() with { Approval = new ToolCallApproval(false, "too risky", "boss") }, Ct);

        Assert.Equal(ToolCallStatus.ApprovalRejected, prepared.Status);
        Assert.Equal("Tool call 'lookup' (call-1) was rejected by the reviewer: too risky", prepared.Message);
        Assert.Equal("too risky", prepared.Reason);
        Assert.Equal("boss", prepared.DecidedBy);
        Assert.Empty(harness.Invoker.Calls);
    }

    [Fact]
    public async Task Prepare_RejectedDecisionWithoutReason_UsesTheShortMessage()
    {
        var harness = CreateHarness(Lookup with { RequiresApproval = true });

        var prepared = await harness.Pipeline.PrepareAsync(
            Request() with { Approval = new ToolCallApproval(false, null, null) }, Ct);

        Assert.Equal("Tool call 'lookup' (call-1) was rejected by the reviewer.", prepared.Message);
    }

    [Fact]
    public async Task Prepare_APersonsOwnChange_AsksForTheSameToolAgain()
    {
        var harness = CreateHarness(Lookup with { RequiresApproval = true });
        var request = Request();
        var own = request with
        {
            Invocation = request.Invocation with { UserId = "ana" },
            Approval = new ToolCallApproval(false, "call it Spring", "ana")
        };

        var prepared = await harness.Pipeline.PrepareAsync(own, Ct);

        Assert.Contains("call 'lookup' again with the same arguments, changing only what was asked", prepared.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prepare_APersonsOwnNo_IsNotToldAsAReview()
    {
        var harness = CreateHarness(Lookup with { RequiresApproval = true });
        var request = Request();
        var own = request with
        {
            Invocation = request.Invocation with { UserId = "ana" },
            Approval = new ToolCallApproval(false, null, "ana")
        };

        var prepared = await harness.Pipeline.PrepareAsync(own, Ct);

        Assert.Contains("no safety or security check stopped it", prepared.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prepare_ApprovedDecision_SetsApprovalGrantedAndApprovedBy()
    {
        var harness = CreateHarness(Lookup with { Risk = ToolRisk.Destructive });

        var prepared = await harness.Pipeline.PrepareAsync(
            Request() with { Approval = new ToolCallApproval(true, null, "boss") }, Ct);

        Assert.Equal(ToolCallStatus.Ready, prepared.Status);
        Assert.True(prepared.Request.Invocation.ApprovalGranted);
        Assert.Equal("boss", prepared.Request.Invocation.ApprovedBy);
    }

    [Fact]
    public async Task Prepare_WhenTheToolNeedsNoApproval_IgnoresADecision()
    {
        var harness = CreateHarness(Lookup);

        var prepared = await harness.Pipeline.PrepareAsync(
            Request() with { Approval = new ToolCallApproval(true, null, "boss") }, Ct);

        Assert.Equal(ToolCallStatus.Ready, prepared.Status);
        Assert.False(prepared.Request.Invocation.ApprovalGranted);
    }

    [Fact]
    public async Task Invoke_Succeeds_ReturnsCompletedWithTheToolName()
    {
        var harness = CreateHarness(Lookup);
        var prepared = await harness.Pipeline.PrepareAsync(Request(), Ct);

        var result = await harness.Pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(ToolCallStatus.Completed, result.Status);
        Assert.Equal("ran lookup", result.Result.Response);
        Assert.Equal("lookup", result.Result.ToolName);
        Assert.Single(harness.Invoker.Calls);
    }

    [Fact]
    public async Task Invoke_Throws_ReturnsFailedWithError()
    {
        var invoker = new RecordingInvoker((_, _) => throw new InvalidOperationException("boom"));
        var harness = CreateHarness(Lookup, invoker: invoker);
        var prepared = await harness.Pipeline.PrepareAsync(Request(), Ct);

        var result = await harness.Pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(ToolCallStatus.Failed, result.Status);
        Assert.Equal("boom", result.Error!.Message);
        Assert.True(result.Result.IsError);
        Assert.Equal("Error: boom", result.Result.Response);
        Assert.Single(harness.Invoker.Calls);
    }

    [Fact]
    public async Task Invoke_Throws_RedactsSecretsInTheFailureTextTheModelAndTheHistoryReceive()
    {
        var invoker = new RecordingInvoker((_, _) =>
            throw new InvalidOperationException("failed Bearer abcdefgh12345 sk-abcdefgh1234 password=hunter2hunter2"));
        var harness = CreateHarness(Lookup, invoker: invoker);
        var prepared = await harness.Pipeline.PrepareAsync(Request(), Ct);

        var result = await harness.Pipeline.InvokeAsync(prepared, Ct);

        Assert.True(result.Result.IsError);
        Assert.StartsWith("Error: failed", result.Result.Response, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefgh12345", result.Result.Response, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-abcdefgh1234", result.Result.Response, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2hunter2", result.Result.Response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invoke_HonoursMaxIndividualToolDuration()
    {
        var invoker = new RecordingInvoker(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return new ToolInvocationResult("call-1", "late");
        });
        var harness = CreateHarness(
            Lookup,
            invoker: invoker,
            limits: new RuntimeLimits(MaxIndividualToolDuration: TimeSpan.FromMilliseconds(100)));
        var prepared = await harness.Pipeline.PrepareAsync(Request(), Ct);

        var started = DateTimeOffset.UtcNow;
        var result = await harness.Pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(ToolCallStatus.Failed, result.Status);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Error);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(ToolCallStatus.NotVisible, ToolErrorCodes.NotVisible)]
    [InlineData(ToolCallStatus.InvalidArguments, ToolErrorCodes.InvalidArguments)]
    [InlineData(ToolCallStatus.Denied, ToolErrorCodes.Denied)]
    [InlineData(ToolCallStatus.ApprovalRequired, ToolErrorCodes.ApprovalRequired)]
    [InlineData(ToolCallStatus.ApprovalRejected, ToolErrorCodes.ApprovalRejected)]
    [InlineData(ToolCallStatus.Limited, ToolErrorCodes.Limited)]
    public async Task Pipeline_SetsTheErrorCodeForEachStatus(ToolCallStatus status, string code)
    {
        var harness = CreateHarness(Lookup);
        var prepared = new PreparedToolCall(Request(), status, Lookup, "refused");

        var result = await harness.Pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(code, result.Result.ErrorCode);
        Assert.True(result.Result.IsError);
        Assert.Equal(status == ToolCallStatus.Limited, result.Result.IsRetryable);
    }

    [Fact]
    public async Task Pipeline_AnInvokerException_IsToolFailed()
    {
        var invoker = new RecordingInvoker((_, _) => throw new InvalidOperationException("boom"));
        var harness = CreateHarness(Lookup, invoker: invoker);

        var result = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(Request(), Ct), Ct);

        Assert.Equal(ToolCallStatus.Failed, result.Status);
        Assert.Equal(ToolErrorCodes.ToolFailed, result.Result.ErrorCode);
        Assert.False(result.Result.IsRetryable);
    }

    [Fact]
    public async Task Pipeline_ATimeout_IsRetryableWithTheTimeoutCode()
    {
        var invoker = new RecordingInvoker(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return new ToolInvocationResult("call-1", "late");
        });
        var harness = CreateHarness(
            Lookup,
            invoker: invoker,
            limits: new RuntimeLimits(MaxIndividualToolDuration: TimeSpan.FromMilliseconds(100)));

        var result = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(Request(), Ct), Ct);

        Assert.Equal(ToolErrorCodes.Timeout, result.Result.ErrorCode);
        Assert.True(result.Result.IsRetryable);
        Assert.Equal("Error: The tool timed out: it did not answer within 0.1 seconds.", result.Result.Response);
    }

    private static RecordingInvoker Slow() => new(async (_, token) =>
    {
        await Task.Delay(TimeSpan.FromSeconds(10), token);
        return new ToolInvocationResult("call-1", "late");
    });

    private static async Task<(ToolCallResult Result, TimeSpan Elapsed)> RunSlowAsync(ToolDescriptor descriptor, RuntimeLimits limits)
    {
        var harness = CreateHarness(descriptor, invoker: Slow(), limits: limits);
        var prepared = await harness.Pipeline.PrepareAsync(Request(), Ct);
        var started = DateTimeOffset.UtcNow;
        var result = await harness.Pipeline.InvokeAsync(prepared, Ct);
        return (result, DateTimeOffset.UtcNow - started);
    }

    [Fact]
    public async Task DescriptorTimeout_CancelsASlowerTool()
    {
        var (result, elapsed) = await RunSlowAsync(
            Lookup with { Timeout = TimeSpan.FromMilliseconds(200) },
            new RuntimeLimits(MaxIndividualToolDuration: TimeSpan.FromSeconds(30)));

        Assert.Equal(ToolCallStatus.Failed, result.Status);
        Assert.Equal(ToolErrorCodes.Timeout, result.Result.ErrorCode);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Took {elapsed}.");
    }

    [Fact]
    public async Task DescriptorTimeout_CannotExceedTheRuntimeLimit()
    {
        var (result, elapsed) = await RunSlowAsync(
            Lookup with { Timeout = TimeSpan.FromSeconds(10) },
            new RuntimeLimits(MaxIndividualToolDuration: TimeSpan.FromMilliseconds(200)));

        Assert.Equal(ToolErrorCodes.Timeout, result.Result.ErrorCode);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Took {elapsed}.");
    }

    [Fact]
    public async Task NoDescriptorTimeout_UsesTheRuntimeLimit()
    {
        var (result, elapsed) = await RunSlowAsync(
            Lookup,
            new RuntimeLimits(MaxIndividualToolDuration: TimeSpan.FromMilliseconds(200)));

        Assert.Equal(ToolErrorCodes.Timeout, result.Result.ErrorCode);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Took {elapsed}.");
    }

    [Fact]
    public async Task ZeroRuntimeLimit_MeansTheDescriptorTimeoutAlone()
    {
        var (result, elapsed) = await RunSlowAsync(
            Lookup with { Timeout = TimeSpan.FromMilliseconds(200) },
            new RuntimeLimits(MaxIndividualToolDuration: TimeSpan.Zero));

        Assert.Equal(ToolErrorCodes.Timeout, result.Result.ErrorCode);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Took {elapsed}.");
    }

    [Fact]
    public async Task MaxConcurrency_SecondCallIsRefusedAsLimitedWithoutInvokingTheTool()
    {
        var gate = new TaskCompletionSource();
        var invoker = new RecordingInvoker(async (context, _) =>
        {
            await gate.Task;
            return new ToolInvocationResult(context.ToolUseId, "done");
        });
        var harness = CreateHarness(Lookup with { MaxConcurrency = 1 }, invoker: invoker);
        var first = harness.Pipeline.InvokeAsync(
            await harness.Pipeline.PrepareAsync(Request(toolUseId: "call-1"), Ct), Ct).AsTask();
        while (harness.Invoker.Calls.Count == 0)
        {
            await Task.Delay(10, Ct);
        }

        var second = await harness.Pipeline.InvokeAsync(
            await harness.Pipeline.PrepareAsync(Request(toolUseId: "call-2"), Ct), Ct);

        Assert.Equal(ToolCallStatus.Limited, second.Status);
        Assert.Equal(ToolErrorCodes.Limited, second.Result.ErrorCode);
        Assert.True(second.Result.IsRetryable);
        Assert.Contains("rate limited for this tenant", second.Result.Response, StringComparison.Ordinal);
        Assert.Single(harness.Invoker.Calls);
        gate.SetResult();
        Assert.Equal(ToolCallStatus.Completed, (await first).Status);
    }

    private sealed class ScriptedLimiter(bool grant) : IToolCallLimiter
    {
        public List<(string Tenant, string Tool)> Asked { get; } = [];

        public int Released { get; private set; }

        public ValueTask<ToolCallPermit> TryEnterAsync(string tenantId, ToolDescriptor descriptor, CancellationToken cancellationToken = default)
        {
            Asked.Add((tenantId, descriptor.Name));
            return ValueTask.FromResult(grant
                ? ToolCallPermit.Granted(() =>
                {
                    Released++;
                    return ValueTask.CompletedTask;
                })
                : ToolCallPermit.Refused(ToolCallPermit.RateReason));
        }
    }

    [Fact]
    public async Task AnInjectedLimiter_DecidesTheCall_AndItsPermitIsReleasedWhenTheCallEnds()
    {
        var refusing = new ScriptedLimiter(grant: false);
        var refused = CreateHarness(Lookup, limiter: refusing);
        var granting = new ScriptedLimiter(grant: true);
        var granted = CreateHarness(Lookup, limiter: granting);

        var refusedResult = await refused.Pipeline.InvokeAsync(await refused.Pipeline.PrepareAsync(Request(), Ct), Ct);
        var grantedResult = await granted.Pipeline.InvokeAsync(await granted.Pipeline.PrepareAsync(Request(), Ct), Ct);

        Assert.Equal(ToolCallStatus.Limited, refusedResult.Status);
        Assert.Empty(refused.Invoker.Calls);
        Assert.Equal([("tenant-a", "lookup")], refusing.Asked);
        Assert.Equal(ToolCallStatus.Completed, grantedResult.Status);
        Assert.Equal(1, granting.Released);
    }

    [Fact]
    public async Task ALimitedCall_IsNotRecordedInTheStepStore_SoARetryCanRun()
    {
        var harness = CreateHarness(Lookup with { MaxCallsPerMinute = 1 });
        var allowed = Request(toolUseId: "call-1");
        var refused = Request(toolUseId: "call-2");
        await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(allowed, Ct), Ct);

        var result = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(refused, Ct), Ct);

        Assert.Equal(ToolCallStatus.Limited, result.Status);
        Assert.Null(await harness.Steps.GetAsync(refused.Invocation.RunId, "tool-call", "call-2", Ct));
    }

    [Fact]
    public async Task TheConcurrencySlot_IsReleasedWhenTheToolThrows()
    {
        var invoker = new RecordingInvoker((_, _) => throw new InvalidOperationException("boom"));
        var harness = CreateHarness(Lookup with { MaxConcurrency = 1 }, invoker: invoker);

        var first = await harness.Pipeline.InvokeAsync(
            await harness.Pipeline.PrepareAsync(Request(toolUseId: "call-1"), Ct), Ct);
        var second = await harness.Pipeline.InvokeAsync(
            await harness.Pipeline.PrepareAsync(Request(toolUseId: "call-2"), Ct), Ct);

        Assert.Equal(ToolCallStatus.Failed, first.Status);
        Assert.Equal(ToolCallStatus.Failed, second.Status);
        Assert.Equal(2, harness.Invoker.Calls.Count);
    }

    [Fact]
    public async Task Pipeline_UsesThePerToolLineLimit()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lari-pipeline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var invoker = new RecordingInvoker((context, _) => ValueTask.FromResult(new ToolInvocationResult(
                context.ToolUseId, string.Join("\n", Enumerable.Range(1, 300).Select(i => $"line {i}")))));
            var harness = CreateHarness(
                Lookup with { MaxOutputLines = 1000 },
                invoker: invoker,
                materializer: new DefaultToolOutputMaterializer(directory));

            var result = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(Request(), Ct), Ct);

            Assert.DoesNotContain("exceeded", result.Result.Response, StringComparison.Ordinal);
            Assert.Contains("line 300", result.Result.Response, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Pipeline_NeverRaisesTheCharacterLimitAboveTheRunBudget()
    {
        var invoker = new RecordingInvoker((context, _) => ValueTask.FromResult(
            new ToolInvocationResult(context.ToolUseId, new string('x', 50_000))));
        var harness = CreateHarness(Lookup with { MaxOutputCharacters = 40_000 }, invoker: invoker);
        var request = Request() with { MaxInlineCharacters = 1_000 };

        var result = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);

        Assert.True(result.Result.Response.Length < 3_000, $"Got {result.Result.Response.Length} characters.");
    }

    [Fact]
    public async Task Pipeline_ASmallerPerToolCharacterLimit_TruncatesEarlier()
    {
        var invoker = new RecordingInvoker((context, _) => ValueTask.FromResult(
            new ToolInvocationResult(context.ToolUseId, new string('x', 5_000))));
        var harness = CreateHarness(Lookup with { MaxOutputCharacters = 500 }, invoker: invoker);
        var request = Request() with { MaxInlineCharacters = 16_000 };

        var result = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);

        Assert.True(result.Result.Response.Length < 2_000, $"Got {result.Result.Response.Length} characters.");
    }

    [Fact]
    public async Task Pipeline_ACompletedCall_HasNoErrorCode()
    {
        var harness = CreateHarness(Lookup);

        var result = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(Request(), Ct), Ct);

        Assert.Null(result.Result.ErrorCode);
    }

    [Fact]
    public async Task Invoke_StoresOnlyTheBoundedResponseInTheStepStore()
    {
        var invoker = new RecordingInvoker((context, _) => ValueTask.FromResult(
            new ToolInvocationResult(context.ToolUseId, new string('x', 20_000_000))));
        var harness = CreateHarness(Lookup, invoker: invoker);
        var request = Request() with { MaxInlineCharacters = 1_000 };

        var result = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);

        var stored = await harness.Steps.GetAsync(request.Invocation.RunId, "tool-call", "call-1", Ct);
        Assert.True(stored!.Completed);
        Assert.True(stored.Response.Length < 5_000, $"The step row held {stored.Response.Length} characters.");
        Assert.Equal(result.Result.Response, stored.Response);
    }

    [Fact]
    public async Task Invoke_WithIdempotency_ReplaysCompletedStep()
    {
        var harness = CreateHarness(Lookup);
        var request = Request();

        var first = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);
        var second = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);

        Assert.Equal("ran lookup", first.Result.Response);
        Assert.Equal(ToolCallStatus.Completed, second.Status);
        Assert.Equal("ran lookup", second.Result.Response);
        Assert.Single(harness.Invoker.Calls);
    }

    [Fact]
    public async Task Invoke_WithIdempotency_SecondConcurrentCallIsRefused()
    {
        var gate = new TaskCompletionSource();
        var invoker = new RecordingInvoker(async (context, _) =>
        {
            await gate.Task;
            return new ToolInvocationResult(context.ToolUseId, "slow");
        });
        var harness = CreateHarness(Lookup, invoker: invoker);
        var request = Request();
        var prepared = await harness.Pipeline.PrepareAsync(request, Ct);

        var first = harness.Pipeline.InvokeAsync(prepared, Ct).AsTask();
        while (invoker.Calls.Count == 0)
        {
            await Task.Delay(5, Ct);
        }

        var second = await harness.Pipeline.InvokeAsync(prepared, Ct);
        gate.SetResult();
        await first;

        Assert.True(second.Result.IsError);
        Assert.Equal("Tool call already in progress for this run and idempotency key.", second.Result.Response);
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public async Task Invoke_WithIdempotency_RecordsAFailureSoARetryIsNotStuckInProgress()
    {
        var invoker = new RecordingInvoker((_, _) => throw new InvalidOperationException("boom"));
        var harness = CreateHarness(Lookup, invoker: invoker);
        var request = Request();

        var first = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);
        var second = await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);

        Assert.Equal(ToolCallStatus.Failed, first.Status);
        Assert.Equal("Error: boom", second.Result.Response);
        Assert.True(second.Result.IsError);
        Assert.Single(invoker.Calls);
    }

    private static ToolCallRequest PlainRequest(ToolCallOrigin origin, string arguments = """{"id":"1"}""", string toolUseId = "call-1")
        => new(new ToolInvocationContext(toolUseId, "lookup", arguments, AgentRunId.Create(), "tenant-a"), origin);

    public static TheoryData<ToolCallOrigin> Origins => new(Enum.GetValues<ToolCallOrigin>());

    [Theory]
    [MemberData(nameof(Origins))]
    public async Task EveryOrigin_ValidatesArguments(ToolCallOrigin origin)
    {
        var harness = CreateHarness(Lookup);

        var prepared = await harness.Pipeline.PrepareAsync(PlainRequest(origin, arguments: "{}"), Ct);

        Assert.Equal(ToolCallStatus.InvalidArguments, prepared.Status);
        Assert.Empty(harness.Invoker.Calls);
    }

    [Theory]
    [MemberData(nameof(Origins))]
    public async Task EveryOrigin_UsesTheStepStore(ToolCallOrigin origin)
    {
        var harness = CreateHarness(Lookup);
        var request = PlainRequest(origin);

        await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);
        await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);

        Assert.Single(harness.Invoker.Calls);
    }

    [Theory]
    [MemberData(nameof(Origins))]
    public async Task EveryOrigin_BoundsTheResult(ToolCallOrigin origin)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lari-pipeline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var invoker = new RecordingInvoker((context, _) => ValueTask.FromResult(new ToolInvocationResult(
                context.ToolUseId, string.Join("\n", Enumerable.Range(1, 300).Select(i => $"line {i}")))));
            var harness = CreateHarness(Lookup, invoker: invoker, materializer: new DefaultToolOutputMaterializer(directory));

            var result = await harness.Pipeline.InvokeAsync(
                await harness.Pipeline.PrepareAsync(PlainRequest(origin), Ct), Ct);

            Assert.Contains("exceeded 200 lines", result.Result.Response, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ACallThatBelongsToNoRun_DoesNotUseTheStepStore()
    {
        var harness = CreateHarness(Lookup);
        var request = new ToolCallRequest(
            new ToolInvocationContext("placeholder:x", "lookup", """{"id":"1"}""", AgentRunId.Empty, "tenant-a"),
            ToolCallOrigin.Placeholder);

        await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);
        await harness.Pipeline.InvokeAsync(await harness.Pipeline.PrepareAsync(request, Ct), Ct);

        Assert.Equal(2, harness.Invoker.Calls.Count);
    }
}
