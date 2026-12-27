using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Runtime.Home;

/// <summary>The channel the history of the home shows for a request. It says where the request came from and decides no access.</summary>
public static class HomeChannels
{
    /// <summary>The channel of a run from how its input arrived and what <c>RunChannelMarks</c> recorded for it.</summary>
    public static HomeChannel Of(InputOrigin origin, string? mark)
    {
        if (origin == InputOrigin.AlexaVoice) return HomeChannel.Alexa;
        return mark switch
        {
            "console" => HomeChannel.Console,
            "whatsapp" => HomeChannel.WhatsApp,
            "telegram" => HomeChannel.Telegram,
            "alexa" => HomeChannel.Alexa,
            // Only the console transcribes speech without naming a channel.
            _ => origin == InputOrigin.VoiceTranscript ? HomeChannel.Console : HomeChannel.Other
        };
    }
}
