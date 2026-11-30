using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliEventParserTests
{
    [Theory]
    [InlineData(AgentExecutionKinds.Codex, """{"type":"thread.started","thread_id":"thread-1"}""", "session", "thread-1", null)]
    [InlineData(AgentExecutionKinds.Codex, """{"type":"item.completed","item":{"id":"item-1","type":"agent_message","text":"Hello"}}""", "item.completed", "item-1", "Hello")]
    [InlineData(AgentExecutionKinds.ClaudeCode, """{"type":"system","subtype":"init","session_id":"session-1"}""", "session", "session-1", null)]
    [InlineData(AgentExecutionKinds.ClaudeCode, """{"type":"stream_event","parent_tool_use_id":null,"event":{"delta":{"type":"text_delta","text":"Hi"}}}""", "text.delta", null, "Hi")]
    [InlineData(AgentExecutionKinds.OpenCode, """{"type":"text","sessionID":"session-1","part":{"id":"part-1","text":"Hello"}}""", "text", "part-1", "Hello")]
    public void ParsesKnownEvents(string kind, string json, string expectedKind, string? expectedId, string? expectedText)
    {
        var observation = CliEventParser.Parse(kind, json);
        Assert.NotNull(observation);
        Assert.Equal(expectedKind, observation.Kind);
        Assert.Equal(expectedId, observation.Id);
        Assert.Equal(expectedText, observation.Text);
    }

    [Fact]
    public void ExtractsUsageWithEachPartBilledOnce()
    {
        var claude = CliEventParser.Parse(AgentExecutionKinds.ClaudeCode,
            """{"type":"result","result":"ok","usage":{"input_tokens":10,"output_tokens":4,"cache_read_input_tokens":5,"cache_creation_input_tokens":3}}""")!.Usage!;
        Assert.Equal((10, 4, 5, 3), (claude.InputTokens, claude.OutputTokens, claude.CacheReadTokens, claude.CacheWriteTokens));

        // Codex input_tokens includes the cached portion.
        var codex = CliEventParser.Parse(AgentExecutionKinds.Codex,
            """{"type":"turn.completed","usage":{"input_tokens":100,"cached_input_tokens":40,"output_tokens":7}}""")!.Usage!;
        Assert.Equal((60, 7, 40), (codex.InputTokens, codex.OutputTokens, codex.CacheReadTokens));

        var opencode = CliEventParser.Parse(AgentExecutionKinds.OpenCode,
            """{"type":"step_finish","sessionID":"s","part":{"id":"p","reason":"stop","tokens":{"input":8,"output":2,"reasoning":1,"cache":{"read":6,"write":4}}}}""")!.Usage!;
        Assert.Equal((8, 2, 6, 4, 1), (opencode.InputTokens, opencode.OutputTokens, opencode.CacheReadTokens, opencode.CacheWriteTokens, opencode.ReasoningTokens));
    }

    [Fact]
    public void EventsWithoutUsageCarryNone()
    {
        Assert.Null(CliEventParser.Parse(AgentExecutionKinds.Codex, """{"type":"turn.completed"}""")!.Usage);
        Assert.Null(CliEventParser.Parse(AgentExecutionKinds.ClaudeCode, """{"type":"result","result":"ok"}""")!.Usage);
    }

    [Fact]
    public void UnknownEventsAreIgnoredAndMalformedItemsAreRejected()
    {
        Assert.Null(CliEventParser.Parse(AgentExecutionKinds.Codex, """{"type":"future.event"}"""));
        Assert.Throws<JsonException>(() => CliEventParser.Parse(AgentExecutionKinds.Codex, """{"type":"item.completed"}"""));
        Assert.ThrowsAny<JsonException>(() => CliEventParser.Parse(AgentExecutionKinds.ClaudeCode, "{"));
    }

    [Fact]
    public void FailedClaudeResultIsNotTreatedAsSuccess()
    {
        var result = CliEventParser.Parse(AgentExecutionKinds.ClaudeCode, """{"type":"result","is_error":true,"result":"failed"}""");
        Assert.Equal("turn.failed", result!.Kind);
    }

    [Fact]
    public void BuildsArgumentsWithoutInterpretingModelAsAnOption()
    {
        var codex = CliArguments.Create(AgentExecutionKinds.Codex, "model");
        Assert.Contains("--ephemeral", codex);
        Assert.Equal("-", codex[^1]);
        Assert.Throws<ArgumentException>(() => CliArguments.Create(AgentExecutionKinds.Codex, "--dangerous"));
        Assert.Throws<ArgumentException>(() => CliArguments.Create(AgentExecutionKinds.ClaudeCode, "model", "relative", "relative"));
        var claude = CliArguments.Create(AgentExecutionKinds.ClaudeCode, "model",
            Path.Combine(Path.GetTempPath(), "mcp.json"), Path.Combine(Path.GetTempPath(), "prompt.txt"));
        Assert.Contains("--strict-mcp-config", claude);
        Assert.Contains("--no-session-persistence", claude);
    }

    // Captured from `opencode run --format json` 2.3.0 against a free OpenCode Zen model, ids shortened.
    [Fact]
    public void OpenCodeSuccessfulStreamYieldsTextAndUsage()
    {
        var text = CliEventParser.Parse(AgentExecutionKinds.OpenCode,
            """{"type":"text","timestamp":1,"sessionID":"ses_1","part":{"id":"prt_2","sessionID":"ses_1","messageID":"msg_1","type":"text","text":"PONG","time":{"start":1,"end":2}}}""")!;
        Assert.Equal(("text", "prt_2", "PONG"), (text.Kind, text.Id, text.Text));
        var finish = CliEventParser.Parse(AgentExecutionKinds.OpenCode,
            """{"type":"step_finish","timestamp":3,"sessionID":"ses_1","part":{"id":"prt_3","type":"step-finish","reason":"stop","cost":0,"tokens":{"input":2901,"output":9,"reasoning":16,"cache":{"read":1792,"write":0}}}}""")!;
        Assert.Equal("stop", finish.FinishReason);
        Assert.Equal(2901, finish.Usage!.InputTokens);
        Assert.Equal(9, finish.Usage.OutputTokens);
        Assert.Equal(1792, finish.Usage.CacheReadTokens);
        Assert.Equal(16, finish.Usage.ReasoningTokens);
        var retry = CliEventParser.Parse(AgentExecutionKinds.OpenCode,
            """{"type":"retry","attempt":2,"error":{"type":"provider.transport","message":"ECONNREFUSED"}}""");
        Assert.Null(retry);
    }

    [Theory]
    [InlineData(AgentExecutionKinds.ClaudeCode, """{"type":"result","is_error":true,"api_error_type":"authentication_error","result":"Invalid API key sk-secret"}""", "authentication_error")]
    [InlineData(AgentExecutionKinds.Codex, """{"type":"turn.failed","error":{"message":"unexpected status 401 Unauthorized: key sk-secret"}}""", "http_401")]
    [InlineData(AgentExecutionKinds.OpenCode, """{"type":"error","sessionID":"s","error":{"type":"provider.free-limit","message":"secret text"}}""", "provider.free-limit")]
    [InlineData(AgentExecutionKinds.OpenCode, """{"type":"error","sessionID":"s","error":{"type":"has spaces and a key sk-secret","message":"x"}}""", "unknown")]
    public void FailureEventsCarryOnlyAnAllowListedCode(string kind, string json, string expected)
    {
        var observation = CliEventParser.Parse(kind, json)!;
        Assert.Equal(expected, observation.ErrorCode);
        Assert.DoesNotContain("secret", observation.ErrorCode);
    }

    [Fact]
    public void CodexErrorEventsAreNoticesNotFailures()
    {
        // Captured from codex-cli 0.169.0 with a rejected key: retries arrive as error events before turn.failed.
        Assert.Equal("notice", CliEventParser.Parse(AgentExecutionKinds.Codex,
            """{"type":"error","message":"Reconnecting... 2/5 (unexpected status 401 Unauthorized)"}""")!.Kind);
        Assert.Equal("turn.failed", CliEventParser.Parse(AgentExecutionKinds.Codex,
            """{"type":"turn.failed","error":{"message":"unexpected status 401"}}""")!.Kind);
    }

    // Lines captured from a real `opencode run --format json` (v2.2.7), ids shortened.
    [Fact]
    public void OpenCodeV2StartAndErrorEventsAreRecognised()
    {
        var start = CliEventParser.Parse(AgentExecutionKinds.OpenCode,
            """{"type":"step_start","timestamp":1794608752869,"sessionID":"ses_1","part":{"id":"prt_1","sessionID":"ses_1","messageID":"msg_1","type":"step-start"}}""");
        Assert.Equal("step_start", start!.Kind);
        var error = CliEventParser.Parse(AgentExecutionKinds.OpenCode,
            """{"type":"error","timestamp":1794608752910,"sessionID":"ses_1","error":{"type":"provider.auth","message":"expired","status":401}}""");
        Assert.Equal("error", error!.Kind);
    }
}
