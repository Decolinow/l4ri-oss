namespace Lari.AI.Providers.OpenAI.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:OpenAITranscription</c>). A tenant cannot
/// widen them through module parameters: it can only ask for a lower limit or a narrower host list.
/// </summary>
public sealed class OpenAITranscriptionHostPolicy
{
    /// <summary>Configuration section of the host policy: <c>Lari:Providers:OpenAITranscription</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:OpenAITranscription";

    /// <summary>Hosts a base URL may use (exact name or subdomain). A tenant <c>AllowedBaseHosts</c> value can only narrow this list.</summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = OpenAITranscriptionOptions.DefaultAllowedBaseHosts;

    /// <summary>Ceiling of the <c>MaxResponseBytes</c> a tenant can ask for.</summary>
    public long MaxResponseBytes { get; set; } = OpenAITranscriptionOptions.DefaultMaxResponseBytes;

    /// <summary>Ceiling of the <c>MaxAudioBytes</c> a tenant can ask for.</summary>
    public long MaxAudioBytes { get; set; } = OpenAITranscriptionOptions.DefaultMaxAudioBytes;

    /// <summary>Ceiling of the <c>TimeoutSeconds</c> a tenant can ask for.</summary>
    public int MaxTimeoutSeconds { get; set; } = 600;
}
