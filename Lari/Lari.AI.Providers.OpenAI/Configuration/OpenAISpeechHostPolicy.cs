namespace Lari.AI.Providers.OpenAI.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:OpenAISpeech</c>). A tenant cannot
/// widen them through module parameters: it can only ask for a lower limit or a narrower host list.
/// </summary>
public sealed class OpenAISpeechHostPolicy
{
    /// <summary>Configuration section of the host policy: <c>Lari:Providers:OpenAISpeech</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:OpenAISpeech";

    /// <summary>Default <see cref="MaxResponseBytes"/>: 50 MiB.</summary>
    public const long DefaultMaxResponseBytes = 50L * 1024 * 1024;
    /// <summary>Default <see cref="MaxTimeoutSeconds"/>: 300 seconds.</summary>
    public const int DefaultMaxTimeoutSeconds = 300;
    /// <summary>Default <see cref="MaxRetries"/>: 5.</summary>
    public const int DefaultMaxRetries = 5;
    /// <summary>Default <see cref="MaxRetryBaseDelaySeconds"/>: 30 seconds.</summary>
    public const int DefaultMaxRetryBaseDelaySeconds = 30;
    /// <summary>Default <see cref="MaxRetryAfterSeconds"/>: 60 seconds.</summary>
    public const int DefaultMaxRetryAfterSeconds = 60;

    /// <summary>
    /// Hosts a base URL may use (exact name or subdomain). A tenant <c>AllowedBaseHosts</c> value can only narrow this
    /// list. An IP literal, <c>localhost</c> or a <c>*.localhost</c> name is accepted only when it is listed here by its
    /// exact name, so pointing the module at a local server is an explicit decision of the operator.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = OpenAISpeechOptions.DefaultAllowedBaseHosts;

    /// <summary>Ceiling of the <c>MaxResponseBytes</c> a tenant can ask for.</summary>
    public long MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;

    /// <summary>Ceiling of the <c>TimeoutSeconds</c> a tenant can ask for. The timeout covers the whole call, retries included.</summary>
    public int MaxTimeoutSeconds { get; set; } = DefaultMaxTimeoutSeconds;

    /// <summary>Ceiling of the <c>MaxRetries</c> a tenant can ask for.</summary>
    public int MaxRetries { get; set; } = DefaultMaxRetries;

    /// <summary>Ceiling of the <c>RetryBaseDelaySeconds</c> a tenant can ask for.</summary>
    public int MaxRetryBaseDelaySeconds { get; set; } = DefaultMaxRetryBaseDelaySeconds;

    /// <summary>Longest wait a <c>Retry-After</c> answer can impose; a larger value is capped, and a wait beyond the call deadline ends the call.</summary>
    public int MaxRetryAfterSeconds { get; set; } = DefaultMaxRetryAfterSeconds;
}
