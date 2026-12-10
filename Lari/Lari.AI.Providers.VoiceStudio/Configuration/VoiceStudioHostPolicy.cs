namespace Lari.AI.Providers.VoiceStudio.Configuration;

/// <summary>
/// Operator policy for the VoiceStudio service address, read from <c>Lari:Providers:VoiceStudio</c> in host
/// configuration. It is the VoiceStudio use of the shared provider endpoint rule (the same as
/// <c>Lari:Providers:WhatsApp</c> and <c>Lari:Providers:Anthropic</c>): the bearer key is only ever sent to a base URL
/// this policy accepts, and a tenant cannot widen it through module parameters.
/// </summary>
public sealed class VoiceStudioHostPolicy
{
    /// <summary>Host configuration section of the operator policy, <c>Lari:Providers:VoiceStudio</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:VoiceStudio";

    /// <summary>Default operator host list: empty. VoiceStudio has no public host, so nothing is accepted until the operator lists one.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = [];

    /// <summary>
    /// Hosts a base URL may use (exact name or subdomain, https only). An IP literal, <c>localhost</c> or a
    /// <c>*.localhost</c> name is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;

    /// <summary>
    /// Accepts an <c>http</c> base URL for a loopback host that is also listed by its exact name in
    /// <see cref="AllowedBaseHosts"/> (a local service). Same rule and name as
    /// <c>Lari:Providers:Anthropic:AllowInsecureLoopback</c>. Default <c>false</c>.
    /// </summary>
    public bool AllowInsecureLoopback { get; set; }

    /// <summary>
    /// Accepts an <c>http</c> base URL for a private-network IP literal (IPv4 10/8, 172.16/12 or 192.168/16, or an
    /// IPv6 unique local fc00::/7 address) that is also listed by its exact address in <see cref="AllowedBaseHosts"/>,
    /// for a service reached on an internal bridge such as a container network gateway. A host name is never
    /// accepted over http by this option. Default <c>false</c>.
    /// </summary>
    public bool AllowInsecurePrivateNetwork { get; set; }
}
