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
    public async Task AChildThatOutlivesItsParentIsKilledWhenTheRunEnds_OnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses a Windows job object; POSIX is covered by the process-tree test.");
        var folder = Directory.CreateTempSubdirectory("lari-cli-orphan-");
        try
        {
            // The grandchild says it started, waits about seven seconds and then says it is still alive. It is told apart by these
            // files and not by a process name, which other tests (and other programs) share.
            var ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
            File.WriteAllLines(Path.Combine(folder.FullName, "child.cmd"),
            [
                "@echo off",
                "echo x> started.txt",
                $"\"{ping}\" -n 8 127.0.0.1 > nul",
                "echo x> survived.txt",
            ]);
            var supervisor = new CliProcessSupervisor();
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

            // cmd exits at once; the script it starts inherits the output pipe, so the run waits for it until the timeout.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.RunAsync(
                cmd, ["/c", "start", "/b", "cmd", "/c", ".\\child.cmd"], folder.FullName,
                FakeCli.Environment(), string.Empty,
                (_, _) => ValueTask.CompletedTask,
                TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

            Assert.True(File.Exists(Path.Combine(folder.FullName, "started.txt")), "The grandchild never started.");
            // Past the moment a grandchild that was left running would have written its second file.
            await Task.Delay(TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken);
            Assert.False(File.Exists(Path.Combine(folder.FullName, "survived.txt")), "The grandchild outlived the run.");
        }
        finally
        {
            try { folder.Delete(recursive: true); }
            catch (IOException) { }
        }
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
            "{\"type\":\"step_finish\",\"timestamp\":3,\"sessionID\":\"ses_1\",\"part\":{\"id\":\"prt_3\",\"type\":\"step-finish\",\"reason\":\"content-filter\",\"cost\":0,\"tokens\":{\"input\":10,\"output\":9,\"reasoning\":0,\"cache\":{\"read\":0,\"write\":0}}}}");

        var error = await Assert.ThrowsAsync<LariException>(() => runner.RunAsync(
            AgentExecutionKinds.OpenCode, executable, arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt",
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));

        Assert.Contains("finish_content-filter", error.Message);
    }

    private static async Task<CliExecutionResult> RunLinesAsync(string kind, params string[] lines)
    {
        var (executable, arguments) = FakeCli.Lines(lines);
        return await new CliExecutionRunner(new CliProcessSupervisor()).RunAsync(
            kind, executable, arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt",
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }

    private static string ClaudeStop(string reason, string? parent = null) =>
        "{\"type\":\"stream_event\",\"parent_tool_use_id\":" + (parent is null ? "null" : "\"" + parent + "\"")
        + ",\"event\":{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"" + reason + "\"},\"usage\":{\"output_tokens\":9}}}";

    private static string ClaudeResult(string? stopReason) =>
        "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"half\""
        + (stopReason is null ? string.Empty : ",\"stop_reason\":\"" + stopReason + "\"") + "}";

    [Fact]
    public async Task ClaudeCodeAnswerStoppedAtTheOutputLimitIsReportedAsCutOff()
    {
        Assert.Equal("length", (await RunLinesAsync(AgentExecutionKinds.ClaudeCode, ClaudeStop("max_tokens"), ClaudeResult(null))).FinishReason);
        Assert.Equal("length", (await RunLinesAsync(AgentExecutionKinds.ClaudeCode, ClaudeResult("max_tokens"))).FinishReason);
        // A later message that finished replaces the earlier cut, and a subagent's stop is not the answer's.
        Assert.Null((await RunLinesAsync(AgentExecutionKinds.ClaudeCode,
            ClaudeStop("max_tokens"), ClaudeStop("end_turn"), ClaudeResult(null))).FinishReason);
        Assert.Null((await RunLinesAsync(AgentExecutionKinds.ClaudeCode,
            ClaudeStop("max_tokens", "toolu_1"), ClaudeResult("end_turn"))).FinishReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenCodeStepStoppedAtTheOutputLimitCompletesAsCutOff(bool withText)
    {
        string[] text = withText
            ? ["{\"type\":\"text\",\"sessionID\":\"ses_1\",\"part\":{\"id\":\"prt_2\",\"type\":\"text\",\"text\":\"PON\"}}"]
            : [];

        var result = await RunLinesAsync(AgentExecutionKinds.OpenCode,
            [.. text, "{\"type\":\"step_finish\",\"sessionID\":\"ses_1\",\"part\":{\"id\":\"prt_3\",\"type\":\"step-finish\",\"reason\":\"length\"}}"]);

        Assert.Equal("length", result.FinishReason);
        Assert.Equal(withText ? "PON" : string.Empty, result.Output);
    }

    [Theory]
    [InlineData("half an ans", "max_tokens")]
    [InlineData("", "max_tokens")]
    [InlineData("the whole answer", "end_turn")]
    public async Task RuntimeReportsHowACliAnswerStopped(string answer, string stopReason)
    {
        var (executable, arguments) = FakeCli.Lines(
            "{\"type\":\"result\",\"is_error\":false,\"result\":\"" + answer + "\",\"stop_reason\":\"" + stopReason + "\"}");
        var plan = new CliExecutionPlan(executable, arguments,
            Path.GetTempPath(), FakeCli.Environment(), "prompt", TimeSpan.FromSeconds(15));
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.ClaudeCode,
            new CliExecutionRunner(new CliProcessSupervisor()), new TestPlanResolver(plan));
        var agent = AgentDefinitions.CreateDefault("Agent", "test") with { ExecutionKind = AgentExecutionKinds.ClaudeCode };
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: new InMemoryRunStore(), executionBackends: [backend]);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "prompt") { TenantId = "tenant-1" },
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        var cut = stopReason == "max_tokens";
        var last = events[^1];
        Assert.Equal(cut ? "length" : null, last.FinishReason);
        if (cut && answer.Length == 0)
        {
            Assert.Equal(AgentRunEventType.RunFailed, last.Type);
            Assert.Equal(new AgentRunError("output_limit_reached", Retryable: false), last.Error);
        }
        else
        {
            Assert.Equal(AgentRunEventType.RunCompleted, last.Type);
            Assert.Equal(cut, System.Text.Json.JsonSerializer.SerializeToElement(last.Data).GetProperty("outputTruncated").GetBoolean());
        }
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
