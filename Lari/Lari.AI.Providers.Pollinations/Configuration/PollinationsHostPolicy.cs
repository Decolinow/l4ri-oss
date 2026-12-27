namespace Lari.AI.Providers.Pollinations.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:Pollinations</c>). A tenant cannot widen them:
/// a tenant <c>BaseUrl</c> outside the list is rejected when the client is created, before the optional key is attached.
/// </summary>
public sealed class PollinationsHostPolicy
{
    /// <summary>Configuration section holding the host policy: <c>Lari:Providers:Pollinations</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:Pollinations";

    /// <summary>Default allowed hosts: only <c>gen.pollinations.ai</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["gen.pollinations.ai"];

    /// <summary>
    /// Hosts the endpoint may use (exact name or subdomain), read from <c>Lari:Providers:Pollinations:AllowedBaseHosts</c> (comma-separated or
    /// indexed children). A host that must use a gateway or a private endpoint lists it here. An IP literal,
    /// <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;

    /// <summary>
    /// Hosts an image result URL named by a response may be fetched from (exact name or subdomain), read from
    /// <c>Lari:Providers:Pollinations:DownloadHostAllowlist</c>. The default is <see cref="PollinationsOptions.DefaultDownloadHostAllowlist"/>.
    /// </summary>
    public IReadOnlyList<string> DownloadHostAllowlist { get; set; } = PollinationsOptions.DefaultDownloadHostAllowlist;
}
