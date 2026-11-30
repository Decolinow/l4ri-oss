using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Domain;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

public sealed class OutboxStatusTransitionTests
{
    [Theory]
    [InlineData(OutboxEntryStatus.Accepted, ChannelMessageStatus.Sent, OutboxEntryStatus.Sent)]
    [InlineData(OutboxEntryStatus.Sent, ChannelMessageStatus.Delivered, OutboxEntryStatus.Delivered)]
    [InlineData(OutboxEntryStatus.Delivered, ChannelMessageStatus.Read, OutboxEntryStatus.Read)]
    [InlineData(OutboxEntryStatus.Accepted, ChannelMessageStatus.Read, OutboxEntryStatus.Read)]
    [InlineData(OutboxEntryStatus.Accepted, ChannelMessageStatus.Failed, OutboxEntryStatus.Failed)]
    public void TryApply_Upgrade_ReturnsTrueWithNext(
        OutboxEntryStatus current,
        ChannelMessageStatus incoming,
        OutboxEntryStatus expected)
    {
        var applied = OutboxStatusTransition.TryApply(current, incoming, out var next);

        Assert.True(applied);
        Assert.Equal(expected, next);
    }

    [Theory]
    [InlineData(OutboxEntryStatus.Read, ChannelMessageStatus.Delivered)]
    [InlineData(OutboxEntryStatus.Read, ChannelMessageStatus.Sent)]
    [InlineData(OutboxEntryStatus.Delivered, ChannelMessageStatus.Sent)]
    [InlineData(OutboxEntryStatus.Sent, ChannelMessageStatus.Failed)]
    [InlineData(OutboxEntryStatus.Delivered, ChannelMessageStatus.Failed)]
    public void TryApply_Downgrade_IsRejected(
        OutboxEntryStatus current,
        ChannelMessageStatus incoming)
    {
        var applied = OutboxStatusTransition.TryApply(current, incoming, out var next);

        Assert.False(applied);
        Assert.Equal(current, next);
    }

    [Theory]
    [InlineData(OutboxEntryStatus.Pending)]
    [InlineData(OutboxEntryStatus.Sending)]
    public void TryApply_NotYetAccepted_IsRejected(OutboxEntryStatus current)
    {
        var applied = OutboxStatusTransition.TryApply(current, ChannelMessageStatus.Read, out var next);

        Assert.False(applied);
        Assert.Equal(current, next);
    }

    [Theory]
    [InlineData(OutboxEntryStatus.Failed)]
    [InlineData(OutboxEntryStatus.DeadLetter)]
    public void TryApply_TerminalState_IsRejected(OutboxEntryStatus current)
    {
        var applied = OutboxStatusTransition.TryApply(current, ChannelMessageStatus.Sent, out var next);

        Assert.False(applied);
        Assert.Equal(current, next);
    }
}
