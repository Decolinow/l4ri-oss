namespace Lari.AI.Channels.WhatsApp.Configuration;

/// <summary>
/// Operator policy for the Graph API base address, read from <c>Lari:Providers:WhatsApp</c> in host configuration. It
/// is the WhatsApp use of the shared provider endpoint rule: the access token is only ever sent to a base address this
/// policy accepts.
/// </summary>
public sealed class WhatsAppHostPolicy
{
    /// <summary>Host configuration section the policy is read from (<c>Lari:Providers:WhatsApp</c>).</summary>
    public const string ConfigurationSection = "Lari:Providers:WhatsApp";

    /// <summary>Hosts allowed when the operator configures none: <c>graph.facebook.com</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["graph.facebook.com"];

    /// <summary>
    /// Hosts the Graph API base address may use (exact name or subdomain, https only). A proxy or regional endpoint is
    /// listed here. An IP literal or <c>localhost</c> is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;

    /// <summary>
    /// Accepts an <c>http</c> base address for a loopback host that is also listed by its exact name in
    /// <see cref="AllowedBaseHosts"/> (local fakes and tests). Same rule and name as
    /// <c>Lari:Providers:Anthropic:AllowInsecureLoopback</c>. Default <c>false</c>.
    /// </summary>
    public bool AllowInsecureLoopback { get; set; }
}
