namespace Lari.AI.Channels.Domain;

/// <summary>
/// Explicit conversation mode controlling whether automation (the agent) may
/// respond on a channel conversation. Used for human-handoff: bot resumes
/// only after <see cref="Lari.AI.Channels.Ports.IHumanHandoffService"/> is
/// satisfied that automation is allowed again.
/// </summary>
public enum ChannelConversationMode
{
    /// <summary>Automation (the agent) answers messages. The only mode assigned by the in-memory resolver.</summary>
    Bot,
    /// <summary>A human agent has taken over; automation must not respond.</summary>
    Human,
    /// <summary>Automation is temporarily suspended; it must not respond.</summary>
    Paused,
    /// <summary>The conversation is closed; automation must not respond.</summary>
    Closed,
}
