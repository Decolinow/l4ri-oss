using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

[Collection("CliProcesses")]
public sealed class CliProcessSupervisorTests
{
    private const string HelloLine = "{\"type\":\"item.completed\",\"item\":{\"id\":\"item-1\",\"type\":\"agent_message\",\"text\":\"hello\"}}";
    private const string TurnCompleted = "{\"type\":\"turn.completed\"}";

    [Fact]
    public async Task BackendStreamsProcessOutput()
    {
        var (executable, arguments) = FakeCli.Lines(HelloLine, TurnCompleted);
        var plan = new CliExecutionPlan(executable, arguments,
            Path.GetTempPath(), FakeCli.Environment(), "prompt", TimeSpan.FromSeconds(15));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex,
            new CliExecutionRunner(new CliProcessSupervisor()), new TestPlanResolver(plan));
        var agent = AgentDefinitions.CreateDefault("Agent", "test");
        var context = new AgentExecutionContext(agent, new AgentRunRequest(agent.Id, "prompt") { TenantId = "tenant-1" },
            AgentRunId.Create(), RuntimeLimits.Default);

        var output = await backend.ExecuteAsync(context, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["hello"], output);
    }

    [Fact]
    public async Task RuntimePublishesCliProcessOutputAsRunEvents()
    {
        var (executable, arguments) = FakeCli.Lines(HelloLine, TurnCompleted);
        var plan = new CliExecutionPlan(executable, arguments,
            Path.GetTempPath(), FakeCli.Environment(), "prompt", TimeSpan.FromSeconds(15));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex,
            new CliExecutionRunner(new CliProcessSupervisor()), new TestPlanResolver(plan));
        var agent = AgentDefinitions.CreateDefault("Agent", "test") with { ExecutionKind = AgentExecutionKinds.Codex };
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: new InMemoryRunStore(), executionBackends: [backend]);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "prompt") { TenantId = "tenant-1" },
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(events, item => item.Type == AgentRunEventType.OutputDeltaProduced && item.Message == "hello");
        Assert.Contains(events, item => item.Type == AgentRunEventType.RunCompleted);
    }

    private sealed class TestPlanResolver(CliExecutionPlan plan) : ICliExecutionPlanResolver
    {
        public ValueTask<CliExecutionPlan> ResolveAsync(AgentExecutionContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(plan);
    }

    [Fact]
    public async Task RunnerIgnoresStdoutNoiseAndSurvivesCodexReconnectNotices()
    {
        var runner = new CliExecutionRunner(new CliProcessSupervisor());
        var deltas = new List<string>();
        var (executable, arguments) = FakeCli.Lines(
            "WARNING: proceeding without helper aliases",
            "{\"type\":\"error\",\"message\":\"Reconnecting... 2/5 (unexpected status 502)\"}",
            HelloLine,
            TurnCompleted);

        var result = await runner.RunAsync(AgentExecutionKinds.Codex, executable,
            arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt",
            (text, _) => { deltas.Add(text); return ValueTask.CompletedTask; },
            TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal("hello", result.Output);
        Assert.Equal(["hello"], deltas);
    }

    [Fact]
    public async Task RunnerProjectsCodexEventsWithoutRepeatingItems()
    {
        var runner = new CliExecutionRunner(new CliProcessSupervisor());
        var deltas = new List<string>();
        var (executable, arguments) = FakeCli.Lines(
            "{\"type\":\"thread.started\",\"thread_id\":\"thread-1\"}", HelloLine, HelloLine, TurnCompleted);

        var result = await runner.RunAsync(AgentExecutionKinds.Codex, executable,
            arguments, Path.GetTempPath(),
            FakeCli.Environment(), "prompt", (text, _) => { deltas.Add(text); return ValueTask.CompletedTask; },
            TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal("hello", result.Output);
        Assert.Equal("thread-1", result.SessionId);
        Assert.Equal(["hello"], deltas);
    }

    [Fact]
    public async Task RunnerRejectsExitWithoutTerminalEvent()
    {
        var runner = new CliExecutionRunner(new CliProcessSupervisor());
        var (executable, arguments) = FakeCli.Lines("{\"type\":\"turn.started\"}");
        var error = await Assert.ThrowsAsync<LariException>(() => runner.RunAsync(
            AgentExecutionKinds.Codex, executable,
            arguments,
            Path.GetTempPath(), FakeCli.Environment(), string.Empty,
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
        Assert.Equal(LariErrorCategory.ProviderError, error.Category);
    }
    [Fact]
    public async Task ReadsOutputWhileDrainingStderrAndPassingInput()
    {
        var lines = new List<string>();
        var supervisor = new CliProcessSupervisor();
        var (executable, arguments) = FakeCli.Script(
            "$inputText = [Console]::In.ReadToEnd(); [Console]::Error.Write('diagnostic'); [Console]::Out.WriteLine($inputText)",
            "input=$(cat); printf 'diagnostic' >&2; printf '%s\\n' \"$input\"");
        var exitCode = await supervisor.RunAsync(
            executable,
            arguments,
            Path.GetTempPath(),
            FakeCli.Environment(),
            "{\"type\":\"test\"}",
            (line, _) => { lines.Add(line); return ValueTask.CompletedTask; },
            TimeSpan.FromSeconds(15),
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal(["{\"type\":\"test\"}"], lines);
    }

    [Fact]
    public async Task RejectsMalformedFinalJson()
    {
        var supervisor = new CliProcessSupervisor();
        var (executable, arguments) = FakeCli.Script("[Console]::Out.Write('partial')", "printf 'partial'");
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => supervisor.RunAsync(
            executable,
            arguments,
            Path.GetTempPath(), FakeCli.Environment(), string.Empty,
            (line, _) =>
            {
                CliEventParser.Parse(Lari.AI.Core.Agents.Domain.AgentExecutionKinds.Codex, line);
                return ValueTask.CompletedTask;
            }, TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EnforcesTimeout()
    {
        var supervisor = new CliProcessSupervisor();
        var (executable, arguments) = FakeCli.Script("Start-Sleep -Seconds 30", "sleep 30");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.RunAsync(
            executable,
            arguments,
            Path.GetTempPath(), FakeCli.Environment(), string.Empty,
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task KillsTheWholeProcessTreeOnTimeout()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "POSIX process groups.");
        var pid = 0;
        var supervisor = new CliProcessSupervisor();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.RunAsync(
            "/bin/sh", ["-c", "sleep 300 & echo $!; wait"], Path.GetTempPath(),
            FakeCli.Environment(), string.Empty,
            (line, _) => { pid = int.Parse(line); return ValueTask.CompletedTask; },
            TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));

        Assert.NotEqual(0, pid);
        var gone = false;
        for (var attempt = 0; attempt < 20 && !gone; attempt++)
        {
            try { System.Diagnostics.Process.GetProcessById(pid).Dispose(); await Task.Delay(100, TestContext.Current.CancellationToken); }
            catch (ArgumentException) { gone = true; }
        }
        Assert.True(gone, "The grandchild process is still running.");
    }

    [Fact]
    public async Task RunnerSkipsAMalformedLineAndStillCompletes()
    {
        var runner = new CliExecutionRunner(new CliProcessSupervisor());
        var (executable, arguments) = FakeCli.Lines("{not json", HelloLine, TurnCompleted);

        var result = await runner.RunAsync(AgentExecutionKinds.Codex, executable, arguments, Path.GetTempPath(),
            FakeCli.Environment(), "prompt", (_, _) => ValueTask.CompletedTask,
            TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal("hello", result.Output);
    }

    [Fact]
    public async Task RunnerFailsAfterTooManyMalformedLines()
    {
        var runner = new CliExecutionRunner(new CliProcessSupervisor());
        var (executable, arguments) = FakeCli.Lines([.. Enumerable.Repeat("{not json", 21), HelloLine, TurnCompleted]);

        var error = await Assert.ThrowsAsync<LariException>(() => runner.RunAsync(
            AgentExecutionKinds.Codex, executable, arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt",
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));

        Assert.Contains("malformed_output", error.Message);
    }

    [Fact]
    public async Task ReturnsTheExitCodeWhenTheProcessExitsWithoutReadingInput()
    {
        var (executable, arguments) = FakeCli.Script("exit 2", "exit 2");

        var exitCode = await new CliProcessSupervisor().RunAsync(executable, arguments, Path.GetTempPath(),
            FakeCli.Environment(), new string('x', 2_000_000), (_, _) => ValueTask.CompletedTask,
            TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal(2, exitCode);
    }

    [Fact]
    public async Task RunnerReportsExitCodeOfACliThatDidNotReadItsInput()
    {
        var (executable, arguments) = FakeCli.Script("exit 2", "exit 2");

        var error = await Assert.ThrowsAsync<LariException>(() => new CliExecutionRunner(new CliProcessSupervisor()).RunAsync(
            AgentExecutionKinds.Codex, executable, arguments, Path.GetTempPath(), FakeCli.Environment(),
            new string('x', 2_000_000), (_, _) => ValueTask.CompletedTask,
            TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));

        Assert.Contains("exit_2", error.Message);
    }

    private static Dictionary<string, string> EnvironmentWithAKey()
    {
        var environment = FakeCli.Environment();
        environment["FAKE_KEY"] = "sk-test-0123456789";
        return environment;
    }

    [Fact]
    public async Task AFailingCliLeavesAScrubbedDiagnosticTail()
    {
        var (executable, arguments) = FakeCli.Script(
            "[Console]::Error.Write(\"boom $env:FAKE_KEY\"); exit 3",
            "printf 'boom %s' \"$FAKE_KEY\" >&2; exit 3");
        string? tail = null;

        var exitCode = await new CliProcessSupervisor().RunAsync(executable, arguments, Path.GetTempPath(),
            EnvironmentWithAKey(), string.Empty, (_, _) => ValueTask.CompletedTask,
            TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken, onDiagnostics: text => tail = text);

        Assert.Equal(3, exitCode);
        Assert.Contains("boom", tail);
        Assert.DoesNotContain("0123456789", tail);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<CliExecutionRunner>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(logLevel + ": " + formatter(state, exception));
    }

    [Fact]
    public async Task TheRunnerLogsTheScrubbedTailOnlyWhenTheAttemptFails()
    {
        var logger = new CapturingLogger();
        var runner = new CliExecutionRunner(new CliProcessSupervisor(), logger);
        var (failing, failingArguments) = FakeCli.Script(
            "[Console]::Error.Write(\"boom $env:FAKE_KEY\"); exit 3",
            "printf 'boom %s' \"$FAKE_KEY\" >&2; exit 3");
        var (succeeding, succeedingArguments) = FakeCli.Script(
            "[Console]::Error.Write('chatter'); [Console]::Out.WriteLine('" + HelloLine + "'); [Console]::Out.WriteLine('" + TurnCompleted + "')",
            "printf 'chatter' >&2; printf '%s\\n' '" + HelloLine + "' '" + TurnCompleted + "'");

        await runner.RunAsync(AgentExecutionKinds.Codex, succeeding, succeedingArguments, Path.GetTempPath(),
            EnvironmentWithAKey(), string.Empty, (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Empty(logger.Messages);

        var error = await Assert.ThrowsAsync<LariException>(() => runner.RunAsync(AgentExecutionKinds.Codex, failing, failingArguments,
            Path.GetTempPath(), EnvironmentWithAKey(), string.Empty, (_, _) => ValueTask.CompletedTask,
            TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));

        Assert.Contains("exit_3", error.Message);
        Assert.DoesNotContain("boom", error.Message);
        var line = Assert.Single(logger.Messages);
        Assert.StartsWith("Warning:", line);
        Assert.Contains("boom", line);
        Assert.DoesNotContain("0123456789", line);
    }

    [Fact]
    public async Task RunnerReportsATimeoutAsItsOwnException()
    {
        var runner = new CliExecutionRunner(new CliProcessSupervisor());
        var (executable, arguments) = FakeCli.Script("Start-Sleep -Seconds 30", "sleep 30");

        var failure = await Assert.ThrowsAsync<CliAttemptTimedOutException>(() => runner.RunAsync(
            AgentExecutionKinds.Codex, executable, arguments, Path.GetTempPath(), FakeCli.Environment(), string.Empty,
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken));

        Assert.Contains("time limit", failure.Message);
    }

    [Fact]
    public async Task ACallerCancellationIsStillACancellation()
    {
        var runner = new CliExecutionRunner(new CliProcessSupervisor());
        var (executable, arguments) = FakeCli.Script("Start-Sleep -Seconds 30", "sleep 30");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(300);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(
            AgentExecutionKinds.Codex, executable, arguments, Path.GetTempPath(), FakeCli.Environment(), string.Empty,
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(30), cancel.Token));
    }

    [Fact]
    public async Task OpenCodeStepThatEndsForAnotherReasonIsReportedWithThatReason()
    {
        var runner = new CliExecutionRunner(new CliProcessSupervisor());
        var (executable, arguments) = FakeCli.Lines(
            "{\"type\":\"text\",\"timestamp\":1,\"sessionID\":\"ses_1\",\"part\":{\"id\":\"prt_2\",\"sessionID\":\"ses_1\",\"messageID\":\"msg_1\",\"type\":\"text\",\"text\":\"PON\",\"time\":{\"start\":1,\"end\":2}}}",
            "{\"type\":\"step_finish\",\"timestamp\":3,\"sessionID\":\"ses_1\",\"part\":{\"id\":\"prt_3\",\"type\":\"step-finish\",\"reason\":\"length\",\"cost\":0,\"tokens\":{\"input\":10,\"output\":9,\"reasoning\":0,\"cache\":{\"read\":0,\"write\":0}}}}");

        var error = await Assert.ThrowsAsync<LariException>(() => runner.RunAsync(
            AgentExecutionKinds.OpenCode, executable, arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt",
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));

        Assert.Contains("finish_length", error.Message);
    }

    // Observed on Windows 11: the shim printed [--tools][][{\"a\":\"b] for these arguments, so the quotes of the JSON argument
    // were not delivered intact. Kept as the reason shims are rejected at validation.
    [Fact(Skip = "CLI-21: documents why shims are rejected")]
    public async Task ACmdShimDoesNotReceiveArgumentsIntact()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows batch shims only.");
        var directory = Path.Combine(Path.GetTempPath(), "lari-shim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var shim = Path.Combine(directory, "echo-args.cmd");
            File.WriteAllText(shim, "@echo off\r\necho [%~1][%~2][%~3]\r\n");
            var lines = new List<string>();

            await new CliProcessSupervisor().RunAsync(shim, ["--tools", "", "{\"a\":\"b c\"}"], directory,
                FakeCli.Environment(), string.Empty, (line, _) => { lines.Add(line); return ValueTask.CompletedTask; },
                TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.Equal(["[--tools][][{\"a\":\"b c\"}]"], lines);
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task CleanupRunsEvenWhenTheCompletionCallbackThrows()
    {
        var cleaned = false;
        var (executable, arguments) = FakeCli.Lines(HelloLine, TurnCompleted);
        var plan = new CliExecutionPlan(executable, arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt", TimeSpan.FromSeconds(15))
        {
            Completed = (_, _) => throw new InvalidOperationException("store down"),
            Cleanup = () => { cleaned = true; return ValueTask.CompletedTask; }
        };
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex,
            new CliExecutionRunner(new CliProcessSupervisor()), new TestPlanResolver(plan));
        var agent = AgentDefinitions.CreateDefault("Agent", "test");
        var context = new AgentExecutionContext(agent, new AgentRunRequest(agent.Id, "prompt") { TenantId = "tenant-1" },
            AgentRunId.Create(), RuntimeLimits.Default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.ExecuteAsync(context, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.True(cleaned);
    }

    private static Task<int> RunSleeper(CliProcessSupervisor supervisor, int seconds)
    {
        var (executable, arguments) = FakeCli.Script($"Start-Sleep -Seconds {seconds}", $"sleep {seconds}");
        return supervisor.RunAsync(executable, arguments, Path.GetTempPath(), FakeCli.Environment(), string.Empty,
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AThirdConcurrentProcessIsRejectedWhenTheLimitIsTwo()
    {
        var supervisor = new CliProcessSupervisor(2, TimeSpan.FromMilliseconds(200));
        var first = RunSleeper(supervisor, 3);
        var second = RunSleeper(supervisor, 3);
        await Task.Delay(500, TestContext.Current.CancellationToken);

        var rejected = await Assert.ThrowsAsync<LariException>(() => RunSleeper(supervisor, 3));

        Assert.Equal(LariErrorCategory.RateLimited, rejected.Category);
        Assert.Equal(new[] { 0, 0 }, await Task.WhenAll(first, second));
    }

    [Fact]
    public async Task AWaitingProcessStartsWhenASlotFrees()
    {
        var supervisor = new CliProcessSupervisor(2, TimeSpan.FromSeconds(10));
        var first = RunSleeper(supervisor, 1);
        var second = RunSleeper(supervisor, 1);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        var third = await RunSleeper(supervisor, 1);

        Assert.Equal(0, third);
        Assert.Equal(new[] { 0, 0 }, await Task.WhenAll(first, second));
    }

    [Fact]
    public async Task ASlotIsGivenBackWhenAnAttemptFails()
    {
        var supervisor = new CliProcessSupervisor(1, TimeSpan.FromMilliseconds(200));
        var (executable, arguments) = FakeCli.Script("exit 4", "exit 4");
        for (var attempt = 0; attempt < 3; attempt++)
            Assert.Equal(4, await supervisor.RunAsync(executable, arguments, Path.GetTempPath(), FakeCli.Environment(), string.Empty,
                (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
    }
}
