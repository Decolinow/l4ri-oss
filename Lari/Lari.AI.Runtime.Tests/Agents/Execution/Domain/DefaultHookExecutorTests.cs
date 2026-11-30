using Lari.AI.Runtime.Tests.Tools.Pipeline;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Execution;
using Moq;
using System.Diagnostics;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class DefaultHookExecutorTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task BashCommandHook_WithLargeOutput_CompletesWithinTheTimeout()
    {
        var output = CreateFileWithBytes(4 * 1024 * 1024);
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: TimeSpan.FromSeconds(30),
            commandAllowlist: Allowlist("print", PrintFileCommand(output)));
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await executor.ExecuteAsync(
                new HookAction(HookActionType.BashCommand, "print"),
                CreateContext(),
                CreateEvent(),
                TestContext.Current.CancellationToken);
        }
        finally
        {
            File.Delete(output);
        }

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task BashCommandHook_WithLargeOutputThenFailure_IsReportedAsFailed()
    {
        var output = CreateFileWithBytes(4 * 1024 * 1024);
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: TimeSpan.FromSeconds(30),
            commandAllowlist: Allowlist("fail", FailAfterPrintingCommand(output)));

        try
        {
            // The hook's exit status is only observed if the executor waits for the process;
            // a fire-and-forget start can never report this failure.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                executor.ExecuteAsync(
                    new HookAction(HookActionType.BashCommand, "fail"),
                    CreateContext(),
                    CreateEvent(),
                    TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Fact]
    public async Task BashCommandHook_ExceedingTheTimeout_IsKilledAndReportedAsFailed()
    {
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: ShortTimeout,
            commandAllowlist: Allowlist("sleep", SleepCommand(TimeSpan.FromSeconds(60))));
        var stopwatch = Stopwatch.StartNew();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync(
                new HookAction(HookActionType.BashCommand, "sleep"),
                CreateContext(),
                CreateEvent(),
                TestContext.Current.CancellationToken));

        stopwatch.Stop();
        Assert.Contains("timed out", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(30),
            $"Expected the hook to be killed at the timeout, but it took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task ExecuteToolHook_WhenAuthorizationDenies_DoesNotInvokeTheTool()
    {
        var invoker = new Mock<IToolInvoker>();
        var registry = new Mock<IToolRegistry>();
        var authorization = new Mock<ILariAuthorizationService>();
        registry
            .Setup(service => service.GetDescriptorAsync(
                "restricted_tool",
                "tenant-1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDescriptor("restricted_tool", "Restricted.", []));
        authorization
            .Setup(service => service.AuthorizeToolAsync(
                It.IsAny<ToolDescriptor>(),
                It.IsAny<ToolInvocationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolAuthorizationDecision.Denied("Execution requires role (admin)."));
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(invoker.Object, registry.Object, authorization.Object));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync(
                new HookAction(HookActionType.ExecuteTool, "restricted_tool"),
                CreateContext(),
                CreateEvent(),
                TestContext.Current.CancellationToken));

        invoker.Verify(
            service => service.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteToolHook_WhenAuthorizationAllows_InvokesTheTool()
    {
        var invoker = new Mock<IToolInvoker>();
        var registry = new Mock<IToolRegistry>();
        var authorization = new Mock<ILariAuthorizationService>();
        registry
            .Setup(service => service.GetDescriptorAsync(
                "open_tool",
                "tenant-1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDescriptor("open_tool", "Open.", []));
        authorization
            .Setup(service => service.AuthorizeToolAsync(
                It.IsAny<ToolDescriptor>(),
                It.IsAny<ToolInvocationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolAuthorizationDecision.Allowed());
        invoker
            .Setup(service => service.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("hook", "ok"));
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(invoker.Object, registry.Object, authorization.Object));

        await executor.ExecuteAsync(
            new HookAction(HookActionType.ExecuteTool, "open_tool"),
            CreateContext(),
            CreateEvent(),
            TestContext.Current.CancellationToken);

        invoker.Verify(
            service => service.InvokeAsync(
                It.Is<ToolInvocationContext>(context => context.ToolName == "open_tool" && context.TenantId == "tenant-1"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteToolHook_WhenTheToolReturnsAnErrorResult_IsReportedAsFailed()
    {
        var invoker = new Mock<IToolInvoker>();
        var registry = new Mock<IToolRegistry>();
        var authorization = new Mock<ILariAuthorizationService>();
        registry
            .Setup(service => service.GetDescriptorAsync("failing_tool", "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDescriptor("failing_tool", "Fails.", []));
        authorization
            .Setup(service => service.AuthorizeToolAsync(
                It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolAuthorizationDecision.Allowed());
        // The reflection invoker turns a ToolExecutionException into an error result; it does not throw.
        invoker
            .Setup(service => service.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("hook", "Error: min must be less than max.", IsError: true)
            {
                ErrorCode = ToolErrorCodes.InvalidArguments
            });
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(invoker.Object, registry.Object, authorization.Object));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync(
                new HookAction(HookActionType.ExecuteTool, "failing_tool"),
                CreateContext(),
                CreateEvent(),
                TestContext.Current.CancellationToken));

        Assert.Contains("min must be less than max", exception.Message);
    }

    [Fact]
    public async Task BashCommandHook_WhoseTargetIsShellText_IsRefusedWithoutRunning()
    {
        // Agent data names a command id. Shell text in the target is not a registered command and must not run.
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: ShortTimeout);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync(
                new HookAction(HookActionType.BashCommand, "exit 9"),
                CreateContext(),
                CreateEvent(),
                TestContext.Current.CancellationToken));

        Assert.Contains("allowlist", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteToolHook_WhenToolIsUnknown_DoesNothing()
    {
        var invoker = new Mock<IToolInvoker>();
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(invoker.Object, Mock.Of<IToolRegistry>()));

        await executor.ExecuteAsync(
            new HookAction(HookActionType.ExecuteTool, "no_such_tool"),
            CreateContext(),
            CreateEvent(),
            TestContext.Current.CancellationToken);

        invoker.Verify(
            service => service.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HookTool_RequiringApproval_IsRefused()
    {
        var invoker = new Mock<IToolInvoker>();
        var registry = new Mock<IToolRegistry>();
        registry
            .Setup(service => service.GetDescriptorAsync("risky_tool", "tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDescriptor("risky_tool", "Risky.", []) { Risk = ToolRisk.Destructive });
        var executor = new DefaultHookExecutor(TestToolPipelines.Create(invoker.Object, registry.Object));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync(
                new HookAction(HookActionType.ExecuteTool, "risky_tool"),
                CreateContext(),
                CreateEvent(),
                TestContext.Current.CancellationToken));

        Assert.Equal("Hook tool 'risky_tool' requires approval and was not run.", exception.Message);
        invoker.Verify(
            service => service.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CommandHook_RunsOnlyForTenantsListedInTheAuthoringOptions()
    {
        // CreateContext() runs as "tenant-1".
        var allowlist = Allowlist("echo", "echo ok");
        var listed = new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: TimeSpan.FromSeconds(30),
            commandAllowlist: allowlist,
            authoringOptions: new HookAuthoringOptions(["TENANT-1"]));
        var notListed = new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: TimeSpan.FromSeconds(30),
            commandAllowlist: allowlist,
            authoringOptions: HookAuthoringOptions.Empty);

        await listed.ExecuteAsync(
            new HookAction(HookActionType.Script, "echo"), CreateContext(), CreateEvent(), TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => notListed.ExecuteAsync(
            new HookAction(HookActionType.BashCommand, "echo"), CreateContext(), CreateEvent(), TestContext.Current.CancellationToken));
        Assert.Contains("CommandHookTenants", error.Message);
        Assert.DoesNotContain("echo ok", error.Message);
    }

    [Fact]
    public void Allowlist_ExposesIdsAndMembershipButNeverCommandText()
    {
        var allowlist = new HookCommandAllowlist(new Dictionary<string, string>
        {
            ["one"] = "secret one",
            ["two"] = "secret two"
        });

        Assert.Equal(["one", "two"], allowlist.CommandIds.OrderBy(id => id).ToArray());
        Assert.True(allowlist.Contains("one"));
        Assert.False(allowlist.Contains("secret one"));
        Assert.False(allowlist.Contains(null));
        Assert.Empty(HookCommandAllowlist.Empty.CommandIds);
    }

    private static HookCommandAllowlist Allowlist(string commandId, string command)
        => new(new Dictionary<string, string> { [commandId] = command });

    private static AgentExecutionContext CreateContext()
    {
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        var request = new AgentRunRequest(agent.Id, "input")
        {
            TenantId = "tenant-1",
            UserId = "user-1"
        };
        return new AgentExecutionContext(agent, request, AgentRunId.Create(), RuntimeLimits.Default);
    }

    private static AgentRunEvent CreateEvent()
        => new(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow);

    private static string CreateFileWithBytes(int length)
    {
        var path = Path.GetTempFileName();
        File.WriteAllBytes(path, new byte[length]);
        return path;
    }

    private static string PrintFileCommand(string path)
        => OperatingSystem.IsWindows()
            ? $"type \"{path}\""
            : $"cat '{path}'";

    private static string FailAfterPrintingCommand(string path)
        => OperatingSystem.IsWindows()
            ? $"type \"{path}\" & exit /b 3"
            : $"cat '{path}'; exit 3";

    private static string SleepCommand(TimeSpan duration)
        => OperatingSystem.IsWindows()
            ? $"ping -n {duration.TotalSeconds + 1:0} 127.0.0.1 > nul"
            : $"sleep {duration.TotalSeconds:0}";
}
