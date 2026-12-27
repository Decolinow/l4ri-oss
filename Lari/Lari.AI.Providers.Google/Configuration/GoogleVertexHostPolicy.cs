namespace Lari.AI.Providers.Google.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:GoogleVertex</c>). A tenant cannot widen them:
/// a tenant <c>ApiEndpoint</c> (and the endpoint derived from <c>Location</c>) outside the list is rejected when the client is created, before the application default credentials are resolved. The value is normalized first: a scheme, port and path are ignored.
/// </summary>
public sealed class GoogleVertexHostPolicy
{
    /// <summary>Configuration section of the host policy: <c>Lari:Providers:GoogleVertex</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:GoogleVertex";

    /// <summary>Default allowed endpoints: <c>googleapis.com</c> (and its subdomains).</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedApiEndpoints = ["googleapis.com"];

    /// <summary>
    /// Hosts the endpoint may use (exact name or subdomain), read from <c>Lari:Providers:GoogleVertex:AllowedApiEndpoints</c> (comma-separated or
    /// indexed children). A host that must use a gateway or a private endpoint lists it here. An IP literal,
    /// <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedApiEndpoints { get; set; } = DefaultAllowedApiEndpoints;

    /// <summary>
    /// <c>Lari:Providers:GoogleVertex:AllowHostCredentials</c>. Off by default: a module built from tenant configuration is refused instead of
    /// using the application default credentials of the host, which would also let the tenant choose the Google Cloud project.
    /// </summary>
    public bool AllowHostCredentials { get; set; }
}
