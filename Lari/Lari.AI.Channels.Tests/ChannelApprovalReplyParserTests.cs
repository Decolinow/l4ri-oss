using System.Text.Json;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Xunit;

namespace Lari.AI.Channels.Tests;

public sealed class ChannelApprovalReplyParserTests
{
    [Theory]
    [InlineData("sim", ChannelApprovalReplyKind.Yes)]
    [InlineData("  SIM!! ", ChannelApprovalReplyKind.Yes)]
    [InlineData("Aprovo.", ChannelApprovalReplyKind.Yes)]
    [InlineData("não", ChannelApprovalReplyKind.No)]
    [InlineData("Nao", ChannelApprovalReplyKind.No)]
    [InlineData("rejeito", ChannelApprovalReplyKind.No)]
    [InlineData("sim, mas sem o lembrete", ChannelApprovalReplyKind.Unclear)]
    [InlineData("talvez", ChannelApprovalReplyKind.Unclear)]
    [InlineData("", ChannelApprovalReplyKind.Unclear)]
    public void TypedText_MustBeExactlyAYesOrNoWord(string text, ChannelApprovalReplyKind expected)
    {
        var reply = ChannelApprovalReplyParser.Parse(Message(ChannelMessageType.Text, text), new ChannelApprovalOptions());

        Assert.Equal(expected, reply.Kind);
        Assert.Null(reply.ButtonPromptId);
    }

    [Fact]
    public void AButton_NamesItsPrompt()
    {
        var id = Guid.CreateVersion7();
        var metadata = $$$$"""{"interactive":{"button_reply":{"id":"{{{{ChannelApprovalReplyParser.RejectButtonId(id)}}}}","title":"Sim"}}}""";

        var reply = ChannelApprovalReplyParser.Parse(Message(ChannelMessageType.Interactive, null, metadata), new ChannelApprovalOptions());

        Assert.Equal(new ChannelApprovalReply(ChannelApprovalReplyKind.No, id), reply);
    }

    [Fact]
    public void AnUnknownButton_OrAnAudio_IsUnclear()
    {
        var options = new ChannelApprovalOptions();
        var button = Message(ChannelMessageType.Interactive, null, """{"interactive":{"button_reply":{"id":"menu:1"}}}""");

        Assert.Equal(ChannelApprovalReplyKind.Unclear, ChannelApprovalReplyParser.Parse(button, options).Kind);
        Assert.Equal(ChannelApprovalReplyKind.SpokenYes, ChannelApprovalReplyParser.Parse(Message(ChannelMessageType.Audio, "sim"), options).Kind);
    }

    [Theory]
    [InlineData("Sim, pode.", ChannelApprovalReplyKind.SpokenYes)]
    [InlineData("pode aprovar sim", ChannelApprovalReplyKind.SpokenYes)]
    [InlineData("pode confirmado", ChannelApprovalReplyKind.SpokenYes)]
    [InlineData("sim, mas antes me diga o valor", ChannelApprovalReplyKind.Unclear)]
    public void ASpokenAgreement_NeverBecomesAnApproval(string said, ChannelApprovalReplyKind expected)
        => Assert.Equal(expected, ChannelApprovalReplyParser.Parse(Message(ChannelMessageType.Audio, said), new ChannelApprovalOptions()).Kind);

    private static InboundChannelMessage Message(ChannelMessageType type, string? text, string metadata = "{}")
        => new("t1", "fake", "account", "conversation", "m1", "sender", null, type, text, DateTimeOffset.UtcNow, null, [], JsonDocument.Parse(metadata));
}
