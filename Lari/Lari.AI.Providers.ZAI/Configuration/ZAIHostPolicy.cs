namespace Lari.AI.Providers.ZAI.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:ZAI</c>). A tenant cannot widen
/// them: the base URL of every tenant client and of the host-wide client must be an https URL on a listed host.
/// </summary>
public sealed class ZAIHostPolicy
{
    /// <summary>Host configuration section of the operator rules, <c>Lari:Providers:ZAI</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:ZAI";

    /// <summary>Default <see cref="AllowedBaseHosts"/>: <c>api.z.ai</c>, which also admits its subdomains.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["api.z.ai"];

    /// <summary>
    /// Hosts a base URL may use (exact name or subdomain). A host that must use a Z.AI-compatible proxy lists it
    /// here. An IP literal, <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;
}
