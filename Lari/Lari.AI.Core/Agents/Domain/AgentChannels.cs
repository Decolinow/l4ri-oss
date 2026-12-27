using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Agents.Domain;

/// <summary>The channels a person or a program reaches an agent through. An agent serves them all unless one is turned off.</summary>
public static class AgentChannels
{
    /// <summary>The web app, with a signed-in session.</summary>
    public const string Web = "web";
    /// <summary>WhatsApp.</summary>
    public const string WhatsApp = "whatsapp";
    /// <summary>The Alexa skill.</summary>
    public const string Alexa = "alexa";
    /// <summary>Programs: personal access tokens, A2A, MCP, the agent protocol and gRPC.</summary>
    public const string Api = "api";

    /// <summary>Every channel an agent can be turned off for.</summary>
    public static IReadOnlyList<string> All { get; } = [Web, WhatsApp, Alexa, Api];

    /// <summary>False only when <paramref name="channel"/> was explicitly turned off for the agent.</summary>
    public static bool Serves(AgentDefinition agent, string? channel)
        => channel is null || agent.DisabledChannels?.Contains(channel, StringComparer.OrdinalIgnoreCase) != true;
}

/// <summary>The reply languages an agent can be set to; the same values as the language preference of a person.</summary>
public static class AgentReplyLanguages
{
    /// <summary>The language of an agent with none set.</summary>
    public const string Default = UserPreferencesPolicy.DefaultLanguage;

    /// <summary>The accepted values.</summary>
    public static IReadOnlyList<string> All { get; } = [Default, "en-US"];
}
