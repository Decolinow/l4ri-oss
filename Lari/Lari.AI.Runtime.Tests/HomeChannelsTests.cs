using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Runtime.Home;
using Xunit;

namespace Lari.AI.Runtime.Tests;

public sealed class HomeChannelsTests
{
    [Theory]
    [InlineData(InputOrigin.Typed, "console", HomeChannel.Console)]
    [InlineData(InputOrigin.Typed, "whatsapp", HomeChannel.WhatsApp)]
    [InlineData(InputOrigin.ChannelVoiceNote, "telegram", HomeChannel.Telegram)]
    [InlineData(InputOrigin.AlexaVoice, null, HomeChannel.Alexa)]
    [InlineData(InputOrigin.VoiceTranscript, null, HomeChannel.Console)]
    [InlineData(InputOrigin.Typed, null, HomeChannel.Other)]
    public void TheChannelFollowsTheMarkOfTheRun(InputOrigin origin, string? mark, HomeChannel channel)
        => Assert.Equal(channel, HomeChannels.Of(origin, mark));
}
