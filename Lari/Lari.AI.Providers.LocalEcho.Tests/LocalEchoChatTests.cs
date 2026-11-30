using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.LocalEcho.Tests;

public sealed class LocalEchoChatTests
{
    [Fact]
    public async Task PlainMessage_IsAnsweredDeterministically()
    {
        using var client = new LocalEchoChatClient();
        var messages = new[] { new ChatMessage(ChatRole.User, "hello there") };

        var first = await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);
        var second = await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Local echo: hello there", first.Text);
        Assert.Equal(first.Text, second.Text);
        Assert.Equal(first.Usage!.InputTokenCount, second.Usage!.InputTokenCount);
        Assert.Equal(first.Usage.OutputTokenCount, second.Usage.OutputTokenCount);
    }

    [Fact]
    public async Task Streaming_YieldsTheSameTextAsOneResponseAndEndsWithUsage()
    {
        using var client = new LocalEchoChatClient();
        var messages = new[] { new ChatMessage(ChatRole.User, "stream me") };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Equal("Local echo: stream me", string.Concat(updates.Select(update => update.Text)));
        Assert.True(updates.Count(update => update.Text.Length > 0) >= 2);
        Assert.Contains(updates[^1].Contents, content => content is UsageContent);
    }

    [Fact]
    public async Task ToolRequest_CallsTheOfferedToolOnceAndThenReportsItsResult()
    {
        using var client = new LocalEchoChatClient();
        var tool = AIFunctionFactory.Create(() => "11111111", "generate_guid");
        var options = new ChatOptions { Tools = [tool] };
        var history = new List<ChatMessage> { new(ChatRole.User, "make one, tool:generate_guid please") };

        var first = await client.GetResponseAsync(history, options, TestContext.Current.CancellationToken);
        var call = Assert.Single(first.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>());
        Assert.Equal("generate_guid", call.Name);
        Assert.Empty(first.Text);

        history.Add(first.Messages.Single());
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "11111111")]));
        var second = await client.GetResponseAsync(history, options, TestContext.Current.CancellationToken);

        Assert.Equal("Local echo: tool generate_guid returned 11111111", second.Text);
        Assert.DoesNotContain(second.Messages.SelectMany(message => message.Contents), content => content is FunctionCallContent);
    }

    [Fact]
    public async Task ToolRequest_ForAToolTheRunDoesNotOffer_SaysSo()
    {
        using var client = new LocalEchoChatClient();

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "tool:delete_everything")],
            new ChatOptions(),
            TestContext.Current.CancellationToken);

        Assert.Equal("Local echo: tool delete_everything is not available to this agent.", response.Text);
    }
}
