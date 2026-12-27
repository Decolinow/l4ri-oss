namespace Lari.AI.Providers.Google.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:GoogleMedia</c>). A tenant cannot widen them:
/// a tenant <c>BaseUrl</c> outside the list is rejected when the client is created, before the access token is requested. The default <c>googleapis.com</c> covers <c>aiplatform.googleapis.com</c> and <c>{region}-aiplatform.googleapis.com</c> by the subdomain rule.
/// </summary>
public sealed class GoogleMediaHostPolicy
{
    /// <summary>Name of the named <see cref="HttpClient"/> the Imagen and Veo clients use.</summary>
    public const string HttpClientName = "lari-google-media";

    /// <summary>Configuration section of the host policy: <c>Lari:Providers:GoogleMedia</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:GoogleMedia";

    /// <summary>Default allowed hosts: <c>googleapis.com</c> (and its subdomains).</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["googleapis.com"];

    /// <summary>
    /// Hosts the endpoint may use (exact name or subdomain), read from <c>Lari:Providers:GoogleMedia:AllowedBaseHosts</c> (comma-separated or
    /// indexed children). A host that must use a gateway or a private endpoint lists it here. An IP literal,
    /// <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;

    /// <summary>
    /// <c>Lari:Providers:GoogleMedia:AllowHostCredentials</c>. Off by default: a module built from tenant configuration is refused instead of
    /// using the application default credentials of the host, which would also let the tenant choose the Google Cloud project.
    /// </summary>
    public bool AllowHostCredentials { get; set; }
}
