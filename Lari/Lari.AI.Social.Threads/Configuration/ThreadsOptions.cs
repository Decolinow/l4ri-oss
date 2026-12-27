namespace Lari.AI.Social.Threads.Configuration;

/// <summary>Settings of the Threads adapter, bound from <c>Modules:threads:*</c> with <c>THREADS_*</c> environment fallbacks.</summary>
public sealed class ThreadsOptions
{
    /// <summary>Base address of the Threads API (default <c>https://graph.threads.net</c>; key <c>ApiBaseUrl</c>).</summary>
    public string ApiBaseUrl { get; set; } = "https://graph.threads.net";

    /// <summary>Host-level OAuth access token (secret), used when the content selects no social account.</summary>
    public string? AccessToken { get; set; }

    /// <summary>Numeric Threads user id that authors the posts, used when the content selects no social account.</summary>
    public string? UserId { get; set; }

    /// <summary>Time limit of one API call.</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;

    /// <summary>How many times the container status is read before giving up.</summary>
    public int ContainerPollAttempts { get; set; } = 10;

    /// <summary>Pause between two container status reads.</summary>
    public int ContainerPollIntervalSeconds { get; set; } = 3;
}
