using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// The Claude Code <c>--output-format stream-json</c> contract as the real-test suite <c>cli</c> relies on it: partial text deltas become the
/// visible answer once, the snapshot and the final result line do not repeat it, usage is reported once with its cache parts, and damaged,
/// unknown or non-JSON lines are tolerated and leave a count (never their content) in the host log.
/// </summary>
[Collection("CliProcesses")]
public sealed class CliClaudeStreamToleranceTests
{
    private const string Init = "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s-1\"}";
    private const string RateLimit = "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"allowed\"}}";
    private const string Delta1 = "{\"type\":\"stream_event\",\"event\":{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"PO\"}}}";
    private const string Delta2 = "{\"type\":\"stream_event\",\"event\":{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"NG\"}}}";
    private const string Snapshot = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"PONG\"}]}}";
    private const string Result = "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"PONG\",\"session_id\":\"s-1\",\"total_cost_usd\":0.0004,\"usage\":{\"input_tokens\":3,\"output_tokens\":5,\"cache_read_input_tokens\":100,\"cache_creation_input_tokens\":20}}";

    private const string Start1 = "{\"type\":\"stream_event\",\"event\":{\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":3,\"cache_read_input_tokens\":100,\"cache_creation_input_tokens\":20,\"output_tokens\":1}}}}";
    private const string Delta1Usage = "{\"type\":\"stream_event\",\"event\":{\"type\":\"message_delta\",\"usage\":{\"output_tokens\":40}}}";
    private const string Start2 = "{\"type\":\"stream_event\",\"event\":{\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":2,\"cache_read_input_tokens\":200,\"cache_creation_input_tokens\":0,\"output_tokens\":1}}}}";
    private const string Delta2Usage = "{\"type\":\"stream_event\",\"event\":{\"type\":\"message_delta\",\"usage\":{\"output_tokens\":7}}}";

    private sealed class CapturingLogger : ILogger<CliExecutionRunner>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(logLevel + ": " + formatter(state, exception));
    }

    private static async Task<(CliExecutionResult Result, List<string> Texts, List<TokenUsage> Usage, CapturingLogger Log)> RunAsync(params string[] lines)
    {
        var log = new CapturingLogger();
        var texts = new List<string>();
        var usage = new List<TokenUsage>();
        var (executable, arguments) = FakeCli.Lines(lines);
        var result = await new CliExecutionRunner(new CliProcessSupervisor(), log).RunAsync(
            AgentExecutionKinds.ClaudeCode, executable, arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt",
            (text, _) => { texts.Add(text); return ValueTask.CompletedTask; }, TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken,
            reported => usage.Add(reported));
        return (result, texts, usage, log);
    }

    [Fact]
    public async Task PartialDeltasAreTheAnswerOnceAndTheSnapshotAndResultLineDoNotRepeatIt()
    {
        var (result, texts, usage, log) = await RunAsync(Init, Delta1, Delta2, Snapshot, Result);

        Assert.Equal("PONG", result.Output);
        Assert.Equal(["PO", "NG"], texts);
        Assert.Equal("s-1", result.SessionId);
        var reported = Assert.Single(usage);
        Assert.Equal((3, 5, 100, 20), (reported.InputTokens, reported.OutputTokens, reported.CacheReadTokens, reported.CacheWriteTokens));
        Assert.Empty(log.Messages);
    }

    [Fact]
    public async Task WithoutPartialDeltasTheResultLineIsTheAnswer()
    {
        var (result, texts, _, _) = await RunAsync(Init, Snapshot, Result);

        Assert.Equal("PONG", result.Output);
        Assert.Equal(["PONG"], texts);
    }

    [Fact]
    public async Task DamagedUnknownAndNonJsonLinesAreToleratedAndTheDamagedOnesAreCountedInTheLogWithoutTheirContent()
    {
        var (result, texts, usage, log) = await RunAsync(
            "Warning: a banner on stdout", Init, "{not json at all SECRET-LINE-CONTENT", RateLimit,
            "{\"no\":\"type\"}", Delta1, "{\"type\":3}", Delta2, Snapshot, Result);

        Assert.Equal("PONG", result.Output);
        Assert.Equal(["PO", "NG"], texts);
        Assert.Single(usage);
        var line = Assert.Single(log.Messages);
        Assert.StartsWith("Warning:", line);
        Assert.Contains("malformed", line, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("3", line);
        Assert.DoesNotContain("SECRET-LINE-CONTENT", line);
        Assert.DoesNotContain("not json", line);
    }

    [Fact]
    public async Task AStreamThatIsMostlyDamagedLogsTheCountBeforeItFails()
    {
        var log = new CapturingLogger();
        var (executable, arguments) = FakeCli.Lines([.. Enumerable.Repeat("{not json", 21), Delta1, Result]);

        var error = await Assert.ThrowsAsync<LariException>(() => new CliExecutionRunner(new CliProcessSupervisor(), log).RunAsync(
            AgentExecutionKinds.ClaudeCode, executable, arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt",
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));

        Assert.Contains("malformed_output", error.Message);
        Assert.Contains(log.Messages, message => message.StartsWith("Warning:", StringComparison.Ordinal) && message.Contains("21"));
    }

    [Fact]
    public async Task AnErrorResultFailsTheAttemptWithItsAllowListedCodeAndNoModelText()
    {
        const string failed = "{\"type\":\"result\",\"subtype\":\"error_during_execution\",\"is_error\":true,\"api_error_type\":\"authentication_error\",\"result\":\"Invalid API key sk-ant-SHOULD-NOT-LEAK\",\"session_id\":\"s-1\"}";

        var error = await Assert.ThrowsAsync<LariException>(() => RunAsync(Init, failed));

        Assert.Contains("authentication_error", error.Message);
        Assert.DoesNotContain("sk-ant", error.Message);
        Assert.DoesNotContain("SHOULD-NOT-LEAK", error.Message);
    }

    [Fact]
    public async Task AnAttemptThatEndsWithoutAResultLineReportsTheUsageItsMessagesShowedOnce()
    {
        var log = new CapturingLogger();
        var usage = new List<TokenUsage>();
        var (executable, arguments) = FakeCli.Lines(Init, Start1, Delta1Usage, Start2, Delta2Usage);

        await Assert.ThrowsAsync<LariException>(() => new CliExecutionRunner(new CliProcessSupervisor(), log).RunAsync(
            AgentExecutionKinds.ClaudeCode, executable, arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt",
            (_, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken, reported => usage.Add(reported)));

        var spent = Assert.Single(usage);
        Assert.Equal((5, 47, 300, 20), (spent.InputTokens, spent.OutputTokens, spent.CacheReadTokens, spent.CacheWriteTokens));
    }

    [Fact]
    public async Task TheResultLineReplacesTheMessageFiguresSoNothingIsCountedTwice()
    {
        var (result, _, usage, _) = await RunAsync(Init, Start1, Delta1Usage, Delta1, Delta2, Snapshot, Result);

        Assert.Equal("PONG", result.Output);
        var reported = Assert.Single(usage);
        Assert.Equal((3, 5, 100, 20), (reported.InputTokens, reported.OutputTokens, reported.CacheReadTokens, reported.CacheWriteTokens));
    }
}
