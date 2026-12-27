namespace Lari.AI.Integrations.HomeAssistant;

/// <summary>The timing of the Home Assistant adapter. The health check interval is in the home options.</summary>
public sealed class HomeAssistantOptions
{
    /// <summary>The longest wait for one REST request.</summary>
    public TimeSpan CallTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest time to open the socket, authenticate and receive the first states.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest a reading waits for the first connection of a tenant.</summary>
    public TimeSpan ReadyTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait for the answer to a ping before the socket is dropped.</summary>
    public TimeSpan PingTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The wait before the first reconnection; it doubles up to <see cref="MaxReconnectDelay"/>.</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between reconnections.</summary>
    public TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether a home may be at a loopback address. Only for tests and development.</summary>
    public bool AllowLoopback { get; set; }
}
