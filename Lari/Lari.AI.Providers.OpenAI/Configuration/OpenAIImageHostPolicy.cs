namespace Lari.AI.Providers.OpenAI.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:OpenAIImage</c>). A tenant cannot widen
/// them through module parameters: it can only ask for a lower timeout or a narrower host list.
/// </summary>
public sealed class OpenAIImageHostPolicy
{
    /// <summary>Configuration section of the host policy: <c>Lari:Providers:OpenAIImage</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:OpenAIImage";

    /// <summary>Default <see cref="MaxTimeoutSeconds"/>: 600 seconds.</summary>
    public const int DefaultMaxTimeoutSeconds = 600;

    /// <summary>Default allowed hosts: only <c>api.openai.com</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["api.openai.com"];

    /// <summary>
    /// Hosts a base URL may use (exact name or subdomain). A tenant <c>AllowedBaseHosts</c> value can only narrow this
    /// list. A host that must use a gateway lists it here. An IP literal, <c>localhost</c> or a <c>*.localhost</c> name
    /// is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;

    /// <summary>Ceiling of the <c>TimeoutSeconds</c> a tenant can ask for. The timeout covers the whole call.</summary>
    public int MaxTimeoutSeconds { get; set; } = DefaultMaxTimeoutSeconds;
}
