using System.Diagnostics;
using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class HookConditionEvaluatorTests
{
    private static AgentRunEvent Event(
        string message = "", string? agent = null, AgentRunEventType type = AgentRunEventType.ToolCallCompleted, object? data = null)
        => new(type, message, DateTimeOffset.UtcNow) { AgentName = agent, Data = data };

    private static bool Matches(string condition, AgentRunEvent @event)
    {
        Assert.True(HookConditionEvaluator.TryParse(condition, out var parsed, out var error), error);
        return parsed!.Evaluate(@event);
    }

    private static string ParseError(string condition)
    {
        Assert.False(HookConditionEvaluator.TryParse(condition, out var parsed, out var error));
        Assert.Null(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
        return error!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyCondition_IsValidAndMatchesEverything(string? condition)
    {
        Assert.True(HookConditionEvaluator.TryParse(condition, out var parsed, out var error));
        Assert.Null(error);
        Assert.True(parsed!.Evaluate(Event("anything")));
        Assert.Null(HookConditionEvaluator.Validate(condition));
    }

    [Theory]
    [InlineData("message contains 'timeout'", "Request Timeout occurred", true)]
    [InlineData("message contains 'timeout'", "all good", false)]
    [InlineData("message == 'done'", "DONE", true)]
    [InlineData("message != 'done'", "done", false)]
    [InlineData("message startswith 'Tool'", "tool x", true)]
    [InlineData("message endswith 'failed'", "it FAILED", true)]
    [InlineData("message endswith 'failed'", "failed later", false)]
    [InlineData("MESSAGE CONTAINS 'x'", "box", true)]
    public void MessageOperators_AreOrdinalAndCaseInsensitive(string condition, string message, bool expected)
        => Assert.Equal(expected, Matches(condition, Event(message)));

    [Fact]
    public void AgentAndTypeFields_ReadTheEvent()
    {
        var evt = Event(agent: "Billing", type: AgentRunEventType.ToolCallStarted);

        Assert.True(Matches("agent == 'billing'", evt));
        Assert.True(Matches("type == 'toolcallstarted'", evt));
        Assert.False(Matches("type == 'RunFailed'", evt));
        Assert.True(Matches("agent != 'support'", Event(agent: null)));
        Assert.False(Matches("agent contains 'a'", Event(agent: null)));
    }

    [Fact]
    public void ToolField_ReadsToolNameFromToolPayloads_AndIsEmptyOtherwise()
    {
        var anonymous = Event(data: new { toolCallId = "1", toolName = "search_documents", result = "x" });
        var dictionary = Event(data: new Dictionary<string, object?> { ["toolName"] = "search_documents" });
        var json = Event(data: JsonDocument.Parse("""{"toolName":"search_documents"}""").RootElement);

        Assert.True(Matches("tool == 'search_documents'", anonymous));
        Assert.True(Matches("tool == 'search_documents'", dictionary));
        Assert.True(Matches("tool == 'search_documents'", json));
        Assert.False(Matches("tool == 'search_documents'", Event(data: new { other = "search_documents" })));
        Assert.False(Matches("tool == 'search_documents'", Event(data: "search_documents")));
        Assert.False(Matches("tool == 'search_documents'", Event()));
        Assert.True(Matches("tool == ''", Event()));
    }

    [Fact]
    public void ToolField_DoesNotReadAnyOtherMember()
    {
        var evt = Event(data: new { toolName = "a", secret = "hunter2" });

        Assert.False(Matches("tool contains 'hunter2'", evt));
    }

    [Fact]
    public void Literals_SupportBothQuotesAndDoubledQuoteEscapes()
    {
        Assert.True(Matches("message == \"it's\"", Event("it's")));
        Assert.True(Matches("message == 'it''s'", Event("it's")));
        Assert.True(Matches("message == \"say \"\"hi\"\"\"", Event("say \"hi\"")));
    }

    [Fact]
    public void Examples_FromTheGuide_Evaluate()
    {
        var evt = Event("an error happened", "billing", data: new { toolName = "search_documents" });

        Assert.True(Matches("tool == 'search_documents' and message contains 'error'", evt));
        Assert.False(Matches("not (agent == 'billing')", evt));
        Assert.True(Matches("not (agent == 'support')", evt));
    }

    [Fact]
    public void AndBindsTighterThanOr()
    {
        // x == 'a' or x == 'b' and y == 'c'  ==  (x == 'a') or ((x == 'b') and (y == 'c'))
        const string condition = "message == 'a' or message == 'b' and agent == 'c'";

        Assert.True(Matches(condition, Event("a", agent: "zzz")));
        Assert.False(Matches(condition, Event("b", agent: "zzz")));
        Assert.True(Matches(condition, Event("b", agent: "c")));
    }

    [Fact]
    public void NotBindsTighterThanAnd_AndParenthesesOverride()
    {
        Assert.True(Matches("not message == 'a' and agent == 'x'", Event("b", agent: "x")));
        Assert.False(Matches("not (message == 'a' and agent == 'x')", Event("a", agent: "x")));
        Assert.True(Matches("not not message == 'a'", Event("a")));
        Assert.True(Matches("(message == 'a' or message == 'b') and agent == 'c'", Event("b", agent: "c")));
        Assert.False(Matches("(message == 'a' or message == 'b') and agent == 'c'", Event("b", agent: "d")));
    }

    [Theory]
    [InlineData("color == 'red'", "unknown field")]
    [InlineData("message like 'x'", "unknown operator")]
    [InlineData("message > 'x'", "unexpected character")]
    [InlineData("message == 'unterminated", "unterminated")]
    [InlineData("message ==", "literal")]
    [InlineData("message == x", "literal")]
    [InlineData("message == 'a' and", "field name")]
    [InlineData("(message == 'a'", "')'")]
    [InlineData("message == 'a')", "unexpected")]
    [InlineData("message == 'a' agent == 'b'", "unexpected")]
    [InlineData("== 'a'", "field name")]
    [InlineData("message == 'a' xor agent == 'b'", "unexpected")]
    public void Invalid_Conditions_AreRejectedWithAnError(string condition, string fragment)
        => Assert.Contains(fragment, ParseError(condition), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Limits_Length_Comparisons_AndDepth()
    {
        var tooLong = "message == '" + new string('a', 500) + "'";
        Assert.True(tooLong.Length > HookConditionEvaluator.MaxLength);
        Assert.Contains("512", ParseError(tooLong));

        var eight = string.Join(" or ", Enumerable.Repeat("message == 'a'", 8));
        var nine = string.Join(" or ", Enumerable.Repeat("message == 'a'", 9));
        Assert.True(HookConditionEvaluator.TryParse(eight, out _, out _));
        Assert.Contains("comparisons", ParseError(nine));

        Assert.True(HookConditionEvaluator.TryParse("((((message == 'a'))))", out _, out _));
        Assert.Contains("nested", ParseError("(((((message == 'a')))))"));
    }

    [Fact]
    public void AdversarialInput_ParsesAndEvaluatesQuickly()
    {
        var notChain = string.Concat(Enumerable.Repeat("not ", 120)) + "message == 'a'";
        var longLiteral = "message contains '" + new string('a', 480) + "'";
        var evt = Event(new string('a', 4000));

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            Assert.True(HookConditionEvaluator.TryParse(notChain, out var chain, out _));
            chain!.Evaluate(evt);
            Assert.True(HookConditionEvaluator.TryParse(longLiteral, out var literal, out _));
            literal!.Evaluate(evt);
            HookConditionEvaluator.TryParse(new string('(', 500), out _, out _);
        }

        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds < 500, $"took {watch.ElapsedMilliseconds} ms for 20 rounds");
    }
}
