namespace Lari.AI.Channels.Alexa;

/// <summary>Settings of the Alexa channel. It stays off until enabled with a tenant; requests are refused until a skill id is set.</summary>
public sealed class AlexaOptions
{
    /// <summary>Turns the channel on.</summary>
    public bool Enabled { get; set; }

    /// <summary>The id of the skill; requests of any other skill are refused. An id saved on screen takes precedence.</summary>
    public string? SkillId { get; set; }

    /// <summary>The tenant the skill serves.</summary>
    public string? TenantId { get; set; }

    /// <summary>The agent that answers a linked person; none means no run.</summary>
    public Guid? RouterAgentId { get; set; }

    /// <summary>The agent that answers an unrecognized voice; none means visitors are refused.</summary>
    public Guid? VisitorAgentId { get; set; }

    /// <summary>The longest a request waits for an answer. Alexa gives up at about eight seconds.</summary>
    public TimeSpan ResponseDeadline { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>How long a run may go unanswered before a progressive response is sent.</summary>
    public TimeSpan ProgressiveAfter { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The longest a voice run may work, also after the deadline of the request that started it.</summary>
    public TimeSpan RunTimeout { get; set; } = TimeSpan.FromMinutes(2);

    internal bool IsOn => Enabled && !string.IsNullOrWhiteSpace(TenantId);
}
