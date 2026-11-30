namespace Lari.AI.Providers.Amazon.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:Bedrock</c>). A tenant cannot widen them:
/// a tenant <c>EndpointOverride</c> outside the list is rejected when the client is created, before AWS credentials are resolved. The value is normalized first (a scheme, port and path are ignored) and a scheme other than https is refused. VPC endpoints (<c>vpce-...amazonaws.com</c>) are covered by the defaults.
/// </summary>
public sealed class BedrockHostPolicy
{
    /// <summary>Configuration section of the host policy: <c>Lari:Providers:Bedrock</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:Bedrock";

    /// <summary>Default allowed endpoint hosts: <c>amazonaws.com</c> and <c>amazonaws.com.cn</c> (and their subdomains).</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedEndpointHosts = ["amazonaws.com", "amazonaws.com.cn"];

    /// <summary>
    /// Hosts the endpoint may use (exact name or subdomain), read from <c>Lari:Providers:Bedrock:AllowedEndpointHosts</c> (comma-separated or
    /// indexed children). A host that must use a gateway or a private endpoint lists it here. An IP literal,
    /// <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedEndpointHosts { get; set; } = DefaultAllowedEndpointHosts;
}
