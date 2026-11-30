namespace Lari.AI.Providers.OpenRouter.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:OpenRouter</c>). A tenant cannot widen
/// them: the base URL of every tenant client and of the host-wide client must be an https URL on a listed host.
/// </summary>
public sealed class OpenRouterHostPolicy
{
    /// <summary>Host configuration section of the operator rules, <c>Lari:Providers:OpenRouter</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:OpenRouter";

    /// <summary>Default <see cref="AllowedBaseHosts"/>: <c>openrouter.ai</c>, which also admits its subdomains.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["openrouter.ai"];

    /// <summary>
    /// Hosts a base URL may use (exact name or subdomain). A host that must use another OpenRouter-compatible gateway
    /// lists it here. An IP literal, <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed by its
    /// exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;
}
