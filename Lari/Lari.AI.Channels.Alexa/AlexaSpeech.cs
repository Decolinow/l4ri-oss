using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;

namespace Lari.AI.Channels.Alexa;

/// <summary>Builds the spoken text and the response envelopes.</summary>
internal static partial class AlexaSpeech
{
    public const int MaxSpokenCharacters = 600;

    private const string Truncated = " O resto está no seu chat.";

    /// <summary>Agent output as short speakable SSML: no markdown, no links, everything escaped.</summary>
    public static string Ssml(string text)
    {
        var plain = Links().Replace(CodeBlocks().Replace(text, " "), "$1");
        plain = Urls().Replace(plain, "um link");
        plain = Marks().Replace(plain, " ");
        var clean = new StringBuilder(plain.Length);
        for (var index = 0; index < plain.Length; index++)
        {
            if (XmlConvert.IsXmlChar(plain[index]))
            {
                clean.Append(plain[index]);
            }
            else if (index + 1 < plain.Length && XmlConvert.IsXmlSurrogatePair(plain[index + 1], plain[index]))
            {
                clean.Append(plain[index]).Append(plain[++index]);
            }
        }

        var spoken = Spaces().Replace(clean.ToString(), " ").Trim();
        if (spoken.Length > MaxSpokenCharacters)
        {
            var end = spoken.LastIndexOf(' ', MaxSpokenCharacters);
            end = end > 0 ? end : MaxSpokenCharacters;
            end -= char.IsHighSurrogate(spoken[end - 1]) ? 1 : 0;
            spoken = spoken[..end] + Truncated;
        }

        return $"<speak>{SecurityElement.Escape(spoken)}</speak>";
    }

    public static JsonObject Say(string text, bool endSession)
    {
        var response = new JsonObject
        {
            ["outputSpeech"] = OutputSpeech(text),
            ["shouldEndSession"] = endSession,
        };
        if (!endSession)
        {
            response["reprompt"] = new JsonObject { ["outputSpeech"] = OutputSpeech("Pode falar.") };
        }

        return Envelope(response);
    }

    public static JsonObject LinkAccount() => Envelope(new JsonObject
    {
        ["outputSpeech"] = OutputSpeech("Vincule a sua conta no aplicativo da Alexa para continuar."),
        ["card"] = new JsonObject { ["type"] = "LinkAccount" },
        ["shouldEndSession"] = true,
    });

    public static JsonObject Empty() => Envelope([]);

    private static JsonObject OutputSpeech(string text) => new() { ["type"] = "SSML", ["ssml"] = Ssml(text) };

    private static JsonObject Envelope(JsonObject response) => new() { ["version"] = "1.0", ["response"] = response };

    [GeneratedRegex("```.*?```", RegexOptions.Singleline)]
    private static partial Regex CodeBlocks();

    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Links();

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex Urls();

    [GeneratedRegex("[*_`#>|~]+")]
    private static partial Regex Marks();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
