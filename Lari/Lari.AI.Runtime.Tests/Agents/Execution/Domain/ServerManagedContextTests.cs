using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class ServerManagedContextTests
{
    private static readonly RuntimeContextBudget Budget = new(1_000_000, 16_000, 1_000_000, 100, 1_500, 16_000, 4d);

    [Fact]
    public void AClientThatCannotShortenTheContextGetsNoServerStrategy()
        => Assert.Null(ServerManagedContext.For(Budget with { Strategy = CompactionStrategy.ServerCompaction }, new Mock<IChatClient>().Object, "model"));

    [Theory]
    [InlineData(200_000, 200_000)]
    [InlineData(10_000, 50_000)]
    public void AConfiguredCompactionTriggerWins(int configured, int trigger)
    {
        var client = new Mock<IChatClient>();
        client
            .Setup(candidate => candidate.GetService(typeof(Func<string?, bool>), ServerManagedContext.ServiceKey))
            .Returns((object)(Func<string?, bool>)(_ => true));
        var budget = Budget with { Strategy = CompactionStrategy.ServerCompaction, ServerCompactionTriggerTokens = configured };

        Assert.Equal(trigger, ServerManagedContext.For(budget, client.Object, "model")!.TriggerTokens);
    }

    [Fact]
    public void WhatPrecedesACompactionBlockIsNotCounted()
    {
        var context = Context(CompactionStrategy.ServerCompaction);
        var compacted = new ChatMessage(ChatRole.Assistant, "answer");
        compacted.Contents.Add(new TextReasoningContent(string.Empty)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [ServerManagedContext.CompactionBlockKey] = "{}" }
        });
        var messages = new[] { new ChatMessage(ChatRole.System, "s"), new ChatMessage(ChatRole.User, "old"), compacted, new ChatMessage(ChatRole.User, "new") };

        Assert.Equal(150_000, context.TriggerTokens);
        Assert.Equal(30, context.Count(messages, _ => 10));
    }

    [Fact]
    public void OldToolResultsAreNotCountedOverTheTrigger()
    {
        var context = Context(CompactionStrategy.ClearToolUses);
        var messages = Enumerable.Range(0, 5)
            .Select(index => new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{index}", "result")]))
            .ToArray();

        Assert.Equal(500, context.Count(messages, _ => 100));
        Assert.Equal(3 * 50_000 + 2 * 16, context.Count(messages, _ => 50_000));
    }

    private static ServerManagedContext Context(CompactionStrategy strategy)
    {
        var client = new Mock<IChatClient>();
        client
            .Setup(candidate => candidate.GetService(typeof(Func<string?, bool>), ServerManagedContext.ServiceKey))
            .Returns((object)(Func<string?, bool>)(_ => true));
        return ServerManagedContext.For(Budget with { Strategy = strategy }, client.Object, "model")!;
    }
}
