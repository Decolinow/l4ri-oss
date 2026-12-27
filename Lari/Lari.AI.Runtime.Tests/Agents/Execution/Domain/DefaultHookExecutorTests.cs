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
            authoringOptions: new HookAuthoringOptions(["tenant-1"]),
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
            authoringOptions: new HookAuthoringOptions(["tenant-1"]),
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
            authoringOptions: new HookAuthoringOptions(["tenant-1"]),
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
    public async Task BashCommandHook_DoesNotInheritTheHostEnvironment_AndReceivesAnEventSummary()
    {
        Environment.SetEnvironmentVariable("LARI_TEST_HOST_SECRET", "value");
        try
        {
            var command = OperatingSystem.IsWindows()
                ? "if defined LARI_TEST_HOST_SECRET exit /b 7 & if not \"%LARI_HOOK_EVENT_TYPE%\"==\"RunStarted\" exit /b 8"
                : "[ -z \"$LARI_TEST_HOST_SECRET\" ] || exit 7; [ \"$LARI_HOOK_EVENT_TYPE\" = RunStarted ] || exit 8";
            var executor = new DefaultHookExecutor(
                TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
                commandTimeout: TimeSpan.FromSeconds(30),
                authoringOptions: new HookAuthoringOptions(["tenant-1"]),
                commandAllowlist: Allowlist("env", command));

            await executor.ExecuteAsync(
                new HookAction(HookActionType.BashCommand, "env"),
                CreateContext(),
                CreateEvent(),
                TestContext.Current.CancellationToken);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARI_TEST_HOST_SECRET", null);
        }
    }

    [Fact]
    public async Task BashCommandHook_WithHugeErrorOutput_ReportsATruncatedMessage()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, new string('e', 3 * 1024 * 1024));
        var command = OperatingSystem.IsWindows()
            ? $"type \"{path}\" 1>&2 & exit /b 3"
            : $"cat '{path}' 1>&2; exit 3";
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: TimeSpan.FromSeconds(30),
            authoringOptions: new HookAuthoringOptions(["tenant-1"]),
            commandAllowlist: Allowlist("noisy", command));

        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                executor.ExecuteAsync(
                    new HookAction(HookActionType.BashCommand, "noisy"),
                    CreateContext(),
                    CreateEvent(),
                    TestContext.Current.CancellationToken));

            Assert.True(exception.Message.Length < 700, $"Message length was {exception.Message.Length}.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task BashCommandHook_BeyondTheHostLimit_IsRefusedWhileTheSlotsAreBusy()
    {
        var executors = Enumerable.Range(0, 5).Select(index => new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: TimeSpan.FromSeconds(20),
            authoringOptions: new HookAuthoringOptions(["tenant-1"]),
            commandAllowlist: Allowlist("sleep", SleepCommand(TimeSpan.FromSeconds(8))))).ToArray();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var running = executors.Take(4).Select(executor => executor.ExecuteAsync(
            new HookAction(HookActionType.BashCommand, "sleep"), CreateContext(), CreateEvent(), cts.Token)).ToArray();
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => executors[4].ExecuteAsync(
            new HookAction(HookActionType.BashCommand, "sleep"), CreateContext(), CreateEvent(), TestContext.Current.CancellationToken));

        Assert.Contains("already running", exception.Message);
        cts.Cancel();
        foreach (var task in running)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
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
            commandTimeout: ShortTimeout,
            authoringOptions: new HookAuthoringOptions(["tenant-1"]));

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
    public async Task CommandHook_WithoutAuthoringOptions_IsRefusedForEveryTenant()
    {
        // The documented default is "no tenant may run a command hook"; omitting the options must not turn the gate off.
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: ShortTimeout,
            commandAllowlist: Allowlist("echo", "echo ok"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(
            new HookAction(HookActionType.BashCommand, "echo"), CreateContext(), CreateEvent(), TestContext.Current.CancellationToken));

        Assert.Contains("CommandHookTenants", error.Message);
    }

    [Fact]
    public async Task CommandHook_WhoseBackgroundChildKeepsThePipesOpen_StopsWaitingAtTheTimeout()
    {
        // The shell exits at once but leaves a child that inherited stdout and stderr. The executor must not wait for the
        // pipes to close: that would hold one of the four host slots for as long as the child lives.
        var command = OperatingSystem.IsWindows()
            ? "start /b ping -n 25 127.0.0.1"
            : "sleep 25 &";
        var executor = new DefaultHookExecutor(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: TimeSpan.FromSeconds(2),
            authoringOptions: new HookAuthoringOptions(["tenant-1"]),
            commandAllowlist: Allowlist("spawn", command));
        var stopwatch = Stopwatch.StartNew();

        await executor.ExecuteAsync(
            new HookAction(HookActionType.BashCommand, "spawn"), CreateContext(), CreateEvent(), TestContext.Current.CancellationToken);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Waited {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task CommandHook_PassesEventNamesToTheCommandWithoutShellMetacharacters()
    {
        // The agent name is written by a tenant. cmd.exe expands %VAR% before it parses the line, so an unquoted use of the
        // variable in an operator's command would run whatever follows an ampersand in the name.
        var directory = Directory.CreateTempSubdirectory("lari-hook-env").FullName;
        var seen = Path.Combine(directory, "seen.txt");
        var marker = Path.Combine(directory, "marker.txt");
        try
        {
            var command = OperatingSystem.IsWindows()
                ? $"echo %LARI_HOOK_AGENT_NAME%> \"{seen}\""
                : $"echo $LARI_HOOK_AGENT_NAME > '{seen}'";
            var executor = new DefaultHookExecutor(
                TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
                commandTimeout: TimeSpan.FromSeconds(30),
                authoringOptions: new HookAuthoringOptions(["tenant-1"]),
                commandAllowlist: Allowlist("show", command));
            var hostile = CreateEvent() with { AgentName = $"a & echo pwned> \"{marker}\" & echo b" };

            await executor.ExecuteAsync(
                new HookAction(HookActionType.BashCommand, "show"), CreateContext(), hostile, TestContext.Current.CancellationToken);

            Assert.False(File.Exists(marker), "The agent name was run as shell text.");
            var written = File.ReadAllText(seen);
            Assert.DoesNotContain("&", written);
            Assert.DoesNotContain("\"", written);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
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

    private static DefaultHookExecutor CommandExecutor(HookAuthoringOptions options, string command, TimeSpan? timeout = null)
        => new(
            TestToolPipelines.Create(Mock.Of<IToolInvoker>(), Mock.Of<IToolRegistry>()),
            commandTimeout: timeout ?? TimeSpan.FromSeconds(30),
            authoringOptions: options,
            commandAllowlist: Allowlist("cmd", command));

    private static Task RunCommand(DefaultHookExecutor executor, string tenant = "tenant-1")
        => RunCommandWith(executor, tenant, TestContext.Current.CancellationToken);

    private static Task RunCommandWith(DefaultHookExecutor executor, string tenant, CancellationToken cancellationToken)
        => executor.ExecuteAsync(new HookAction(HookActionType.BashCommand, "cmd"), CreateContext(tenant), CreateEvent(), cancellationToken);

    private static string DumpEnvironmentCommand(string file)
        => OperatingSystem.IsWindows() ? $"set > \"{file}\"" : $"env > '{file}'";

    [Fact]
    public async Task CommandHook_StartsWithOnlyTheHookVariablesAndAMinimalPath()
    {
        var directory = Directory.CreateTempSubdirectory("lari-hook-iso").FullName;
        var dump = Path.Combine(directory, "env.txt");
        Environment.SetEnvironmentVariable("LARI_TEST_HOST_SECRET", "value");
        try
        {
            await RunCommand(CommandExecutor(new HookAuthoringOptions(["tenant-1"]), DumpEnvironmentCommand(dump)));

            var names = File.ReadAllLines(dump).Select(line => line.Split('=', 2)[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("LARI_HOOK_EVENT_TYPE", names);
            Assert.Contains("PATH", names);
            Assert.DoesNotContain("LARI_TEST_HOST_SECRET", names);
            Assert.DoesNotContain(OperatingSystem.IsWindows() ? "TEMP" : "HOME", names);
            Assert.DoesNotContain(OperatingSystem.IsWindows() ? "USERPROFILE" : "LANG", names);
            var path = File.ReadAllLines(dump).First(line => line.StartsWith("PATH=", StringComparison.OrdinalIgnoreCase))[5..];
            Assert.DoesNotContain(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), path);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal("/usr/local/bin:/usr/bin:/bin", path);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARI_TEST_HOST_SECRET", null);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CommandHook_OfATenantListedToInheritTheEnvironment_KeepsTheEarlierVariables()
    {
        var directory = Directory.CreateTempSubdirectory("lari-hook-iso").FullName;
        var dump = Path.Combine(directory, "env.txt");
        var inherited = OperatingSystem.IsWindows() ? "TEMP" : "TZ";
        var previous = Environment.GetEnvironmentVariable(inherited);
        if (!OperatingSystem.IsWindows())
        {
            Environment.SetEnvironmentVariable("TZ", "Etc/UTC");
        }

        try
        {
            var options = new HookAuthoringOptions(["tenant-1", "tenant-2"], ["tenant-1"]);
            await RunCommand(CommandExecutor(options, DumpEnvironmentCommand(dump)));
            var inheriting = File.ReadAllLines(dump).Select(line => line.Split('=', 2)[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains(inherited, inheriting);

            // The other listed tenant does not inherit: the opt-in is per tenant.
            await RunCommand(CommandExecutor(options, DumpEnvironmentCommand(dump)), "tenant-2");
            var restricted = File.ReadAllLines(dump).Select(line => line.Split('=', 2)[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(inherited, restricted);
        }
        finally
        {
            Environment.SetEnvironmentVariable(inherited, previous);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CommandHook_RunsInAFreshEmptyFolderUnderTheScratchRoot_DeletedAfterwards()
    {
        var directory = Directory.CreateTempSubdirectory("lari-hook-iso").FullName;
        var scratchRoot = Path.Combine(directory, "scratch");
        var where = Path.Combine(directory, "cwd.txt");
        var listing = Path.Combine(directory, "listing.txt");
        try
        {
            var command = OperatingSystem.IsWindows()
                ? $"cd > \"{where}\" & dir /b > \"{listing}\" & echo left> leftover.txt"
                : $"pwd > '{where}'; ls -A > '{listing}'; echo left > leftover.txt";
            var executor = CommandExecutor(new HookAuthoringOptions(["tenant-1"]) { ScratchRoot = scratchRoot }, command);

            await RunCommand(executor);
            await RunCommand(executor);

            var cwd = File.ReadAllText(where).Trim();
            Assert.StartsWith(Path.GetFullPath(scratchRoot), Path.GetFullPath(cwd), StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(Path.GetFullPath(scratchRoot).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(cwd));
            Assert.Equal(string.Empty, File.ReadAllText(listing).Trim()); // the second run saw nothing of the first
            Assert.Empty(Directory.GetFileSystemEntries(scratchRoot)); // and both folders are gone
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CommandHook_HasAClosedStandardInput()
    {
        // sort (Windows) and cat read the input until it ends; with an open stdin they would wait for the time limit.
        var command = OperatingSystem.IsWindows() ? "sort > nul" : "cat > /dev/null";
        var stopwatch = Stopwatch.StartNew();

        await RunCommand(CommandExecutor(new HookAuthoringOptions(["tenant-1"]), command, TimeSpan.FromSeconds(20)));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task CommandHook_ThatWritesMoreThanTheOutputCap_IsKilledAndFails()
    {
        var output = CreateFileWithBytes(1024 * 1024);
        try
        {
            var options = new HookAuthoringOptions(["tenant-1"]) { MaxCommandOutputBytes = 10_000 };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => RunCommand(CommandExecutor(options, PrintFileCommand(output))));

            Assert.Contains("bytes of output", error.Message);
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Fact]
    public async Task CommandHook_OneTenantAtItsShareIsRefused_WhileAnotherTenantStillRuns()
    {
        var options = new HookAuthoringOptions(["noisy", "quiet"]);
        var executor = CommandExecutor(options, SleepCommand(TimeSpan.FromSeconds(8)), TimeSpan.FromSeconds(20));
        var quick = CommandExecutor(options, "exit 0", TimeSpan.FromSeconds(20));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var running = new[] { RunCommandWith(executor, "noisy", cts.Token), RunCommandWith(executor, "noisy", cts.Token) };
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        await RunCommand(quick, "quiet"); // not held back by the noisy tenant
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunCommand(executor, "noisy"));

        Assert.Contains("of this tenant", error.Message);
        cts.Cancel();
        foreach (var task in running)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
    }

    private static HookCommandAllowlist Allowlist(string commandId, string command)
        => new(new Dictionary<string, string> { [commandId] = command });

    private static AgentExecutionContext CreateContext(string tenant = "tenant-1")
    {
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        var request = new AgentRunRequest(agent.Id, "input")
        {
            TenantId = tenant,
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
