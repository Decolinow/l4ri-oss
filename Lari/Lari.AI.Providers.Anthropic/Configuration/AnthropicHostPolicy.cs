namespace Lari.AI.Providers.Anthropic.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:Anthropic</c>). A tenant cannot widen
/// them through module parameters.
/// </summary>
public sealed class AnthropicHostPolicy
{
    /// <summary>Configuration section of the host policy: <c>Lari:Providers:Anthropic</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:Anthropic";

    /// <summary>Default operator host list: the Anthropic API only.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["api.anthropic.com"];

    /// <summary>
    /// Hosts a base URL may use (exact name or subdomain). A host that must use a gateway adds it here. An IP literal,
    /// <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;

    /// <summary>
    /// Accepts an <c>http</c> base URL for a loopback host that is also listed by its exact name in
    /// <see cref="AllowedBaseHosts"/> (local gateways and tests). Default false.
    /// </summary>
    public bool AllowInsecureLoopback { get; set; }
}
