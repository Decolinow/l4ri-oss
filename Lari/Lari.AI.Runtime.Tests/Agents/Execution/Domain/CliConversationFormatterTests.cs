using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliConversationFormatterTests
{
    [Fact]
    public void PreservesToolRoundAndExcludesProtectedReasoning()
    {
        var sessionId = Guid.CreateVersion7();
        var history = new List<ChatMessageRecord>
        {
            Message(sessionId, ChatRole.User, "old prompt"),
            Message(sessionId, ChatRole.Assistant, null) with
            {
                AIContents =
                [
                    new TextReasoningContent("private reasoning") { ProtectedData = "signature" },
                    new FunctionCallContent("call-1", "lookup", new Dictionary<string, object?> { ["key"] = "value" })
                ]
            },
            Message(sessionId, ChatRole.Tool, null) with
            {
                AIContents = [new FunctionResultContent("call-1", "result")]
            }
        };
        var formatted = CliConversationFormatter.Format(Context(history, "new prompt"), 10000);
        Assert.DoesNotContain("signature", formatted);
        Assert.DoesNotContain("private reasoning", formatted);
        using var document = JsonDocument.Parse(formatted[formatted.IndexOf('{')..]);
        var root = document.RootElement;
        Assert.Equal("new prompt", root.GetProperty("current_user_message").GetString());
        var turn = root.GetProperty("history")[0];
        Assert.Equal("call-1", turn[1].GetProperty("content")[0].GetProperty("id").GetString());
        Assert.Equal("call-1", turn[2].GetProperty("content")[0].GetProperty("id").GetString());
    }

    [Fact]
    public void RejectsIncompleteToolRound()
    {
        var sessionId = Guid.CreateVersion7();
        var history = new List<ChatMessageRecord>
        {
            Message(sessionId, ChatRole.User, "old prompt"),
            Message(sessionId, ChatRole.Assistant, null) with
            {
                AIContents = [new FunctionCallContent("call-1", "lookup", null)]
            }
        };
        Assert.Throws<InvalidDataException>(() => CliConversationFormatter.Format(Context(history, "next"), 10000));
    }

    [Fact]
    public void DropsOldestWholeTurnWhenContextIsLimited()
    {
        var sessionId = Guid.CreateVersion7();
        var history = new List<ChatMessageRecord>
        {
            Message(sessionId, ChatRole.User, new string('a', 500)),
            Message(sessionId, ChatRole.Assistant, "old answer"),
            Message(sessionId, ChatRole.User, "recent question"),
            Message(sessionId, ChatRole.Assistant, "recent answer")
        };
        var formatted = CliConversationFormatter.Format(Context(history, "current"), 520);
        Assert.Contains("recent question", formatted);
        Assert.DoesNotContain("old answer", formatted);
        Assert.Contains("\"turns_omitted_for_size\":1", formatted);
    }

    [Fact]
    public void SaysWhenOlderMessagesWereNotLoaded()
    {
        var sessionId = Guid.CreateVersion7();
        var history = new List<ChatMessageRecord> { Message(sessionId, ChatRole.User, "q"), Message(sessionId, ChatRole.Assistant, "a") };
        var context = Context(history, "now") with { HistoryHasOlderMessages = true };

        var formatted = CliConversationFormatter.Format(context, 10_000);

        Assert.Contains("\"older_messages_not_loaded\":true", formatted);
        Assert.DoesNotContain("earlier_history_not_included", CliConversationFormatter.Format(Context(history, "now"), 10_000));
    }

    private static ChatMessageRecord Message(Guid sessionId, ChatRole role, string? content) =>
        new(Guid.CreateVersion7(), sessionId, role, DateTimeOffset.UtcNow) { Content = content };

    private static AgentExecutionContext Context(IReadOnlyList<ChatMessageRecord> history, string input)
    {
        var agent = AgentDefinitions.CreateDefault("agent", "test");
        return new AgentExecutionContext(agent, new AgentRunRequest(agent.Id, input) { TenantId = "tenant" },
            AgentRunId.Create(), RuntimeLimits.Default) { History = history };
    }
}
