using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class ToolPairSanitizerTests
{
    private static ChatMessage Call(params string[] ids) =>
        new(ChatRole.Assistant, ids.Select(id => (AIContent)new FunctionCallContent(id, "tool")).ToList());

    private static ChatMessage Result(params string[] ids) =>
        new(ChatRole.Tool, ids.Select(id => (AIContent)new FunctionResultContent(id, "ok")).ToList());

    [Fact]
    public void Sanitize_SaysACallStillWaitingForApprovalWasNotInterrupted()
    {
        var input = new List<ChatMessage> { new(ChatRole.User, "go"), Call("c1"), new(ChatRole.User, "and?") };

        var output = ToolPairSanitizer.Sanitize(input, new HashSet<string> { "c1" });

        var result = Assert.Single(output[2].Contents.OfType<FunctionResultContent>());
        Assert.Equal(ToolPairSanitizer.AwaitingApprovalResult, result.Result);
    }

    [Fact]
    public void Sanitize_DropsAToolMessageWithNoPrecedingCall()
    {
        var input = new List<ChatMessage>
        {
            Result("c1"),
            new(ChatRole.User, "hello"),
            new(ChatRole.Assistant, "hi")
        };

        var output = ToolPairSanitizer.Sanitize(input);

        Assert.Equal(2, output.Count);
        Assert.All(output, m => Assert.NotEqual(ChatRole.Tool, m.Role));
    }

    [Fact]
    public void Sanitize_DropsOnlyTheOrphanResultInsideAToolMessage()
    {
        var input = new List<ChatMessage>
        {
            new(ChatRole.User, "go"),
            Call("c1"),
            Result("c1", "stray")
        };

        var output = ToolPairSanitizer.Sanitize(input);

        var tool = Assert.Single(output, m => m.Role == ChatRole.Tool);
        var result = Assert.Single(tool.Contents.OfType<FunctionResultContent>());
        Assert.Equal("c1", result.CallId);
    }

    [Fact]
    public void Sanitize_AddsASyntheticResultForAnUnansweredCall()
    {
        var input = new List<ChatMessage>
        {
            new(ChatRole.User, "go"),
            Call("c1", "c2"),
            Result("c1")
        };

        var output = ToolPairSanitizer.Sanitize(input);

        var results = output.Single(m => m.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().ToList();
        Assert.Equal(["c1", "c2"], results.Select(r => r.CallId).ToArray());
        Assert.Equal(ToolPairSanitizer.InterruptedResult, results[1].Result?.ToString());
    }

    [Fact]
    public void Sanitize_AddsTheSyntheticResultRightAfterTheAssistantMessage()
    {
        var input = new List<ChatMessage>
        {
            new(ChatRole.User, "go"),
            Call("c1"),
            new(ChatRole.User, "again")
        };

        var output = ToolPairSanitizer.Sanitize(input);

        Assert.Equal(4, output.Count);
        Assert.Equal(ChatRole.Assistant, output[1].Role);
        Assert.Equal(ChatRole.Tool, output[2].Role);
        Assert.Equal("c1", output[2].Contents.OfType<FunctionResultContent>().Single().CallId);
        Assert.Equal(ChatRole.User, output[3].Role);
    }

    [Fact]
    public void Sanitize_LeavesAValidConversationUntouched()
    {
        var input = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "go"),
            Call("c1"),
            Result("c1"),
            new(ChatRole.Assistant, "done")
        };

        var output = ToolPairSanitizer.Sanitize(input);

        Assert.Equal(input.Count, output.Count);
        for (var i = 0; i < input.Count; i++)
        {
            Assert.Same(input[i], output[i]);
        }
    }

    [Fact]
    public void Sanitize_KeepsSystemAndUserMessagesInOrder()
    {
        var input = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "one"),
            Result("orphan"),
            new(ChatRole.System, "sys2"),
            new(ChatRole.User, "two")
        };

        var output = ToolPairSanitizer.Sanitize(input);

        Assert.Equal(["sys", "one", "sys2", "two"], output.Select(m => m.Text).ToArray());
    }
}
