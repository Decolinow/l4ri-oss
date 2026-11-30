using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliHistoryCursorTests
{
    private static ChatMessageRecord Message(ChatRole role, string text) =>
        new(Guid.NewGuid(), Guid.NewGuid(), role, DateTimeOffset.UtcNow) { Content = text };

    [Fact]
    public void TheCursorOfATurnIsWhatTheNextTurnExpects()
    {
        var user = Message(ChatRole.User, "q");
        var assistant = Message(ChatRole.Assistant, "a");
        var committed = CliHistoryCursor.Next([], "q");

        Assert.Equal(committed, CliHistoryCursor.Expected([user, assistant]));
    }

    [Fact]
    public void ALaterTurnExpectsTheCursorItsPredecessorCommitted()
    {
        var first = Message(ChatRole.User, "q1");
        var firstAnswer = Message(ChatRole.Assistant, "a1");
        var second = Message(ChatRole.User, "q2");
        var secondAnswer = Message(ChatRole.Assistant, "a2");
        var committedBySecondTurn = CliHistoryCursor.Next([first, firstAnswer], "q2");

        Assert.Equal(committedBySecondTurn, CliHistoryCursor.Expected([first, firstAnswer, second, secondAnswer]));
        // A window that starts later sees the same anchor message.
        Assert.Equal(committedBySecondTurn, CliHistoryCursor.Expected([firstAnswer, second, secondAnswer]));
    }

    [Fact]
    public void AnEditedUserMessageOrADifferentAnchorChangesTheCursor()
    {
        var anchor = Message(ChatRole.Assistant, "a0");
        var committed = CliHistoryCursor.Next([anchor], "q1");

        Assert.NotEqual(committed, CliHistoryCursor.Expected([anchor, Message(ChatRole.User, "edited"), Message(ChatRole.Assistant, "a1")]));
        Assert.NotEqual(committed, CliHistoryCursor.Expected([Message(ChatRole.Assistant, "a0"), Message(ChatRole.User, "q1"), Message(ChatRole.Assistant, "a1")]));
    }

    [Fact]
    public void AHistoryThatDoesNotEndWithAnExchangeExpectsNothing()
    {
        Assert.Equal(0, CliHistoryCursor.Expected([]));
        Assert.Equal(0, CliHistoryCursor.Expected([Message(ChatRole.User, "q")]));
        Assert.Equal(0, CliHistoryCursor.Expected([Message(ChatRole.Assistant, "a"), Message(ChatRole.User, "q")]));
    }

    [Fact]
    public void ACursorIsPositiveAndStable()
    {
        var anchor = new ChatMessageRecord(Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.NewGuid(), ChatRole.Assistant, DateTimeOffset.UtcNow);

        var value = CliHistoryCursor.Next([anchor], "question");

        Assert.True(value > 0);
        Assert.Equal(value, CliHistoryCursor.Next([anchor], "question"));
    }
}
