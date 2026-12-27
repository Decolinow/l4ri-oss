using Lari.AI.Core.Providers.Domain;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>
/// Operator policy for the OAuth sign-in of remote MCP servers, read from <c>Lari:Runtime:Mcp:OAuth</c> in host configuration.
/// Everything is off by default: without <see cref="Enabled"/> no OAuth block can be saved and the routes answer <c>404</c>;
/// with an empty <see cref="AllowedAuthorizationServerHosts"/> every flow is refused.
/// </summary>
public sealed class McpOAuthOptions
{
    /// <summary>Configuration section name.</summary>
    public const string ConfigurationSection = McpRemoteOptions.ConfigurationSection + ":OAuth";
    /// <summary>Configuration key of the list of authorization server hosts that are allowed.</summary>
    public const string HostsKey = ConfigurationSection + ":AllowedAuthorizationServerHosts";

    /// <summary>Default lifetime, in minutes, of an authorization attempt.</summary>
    public const int DefaultAttemptLifetimeMinutes = 10;
    /// <summary>Default number of seconds before expiry at which a token is refreshed.</summary>
    public const int DefaultRefreshSkewSeconds = 60;

    /// <summary>Master switch (default <c>false</c>).</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Hosts the metadata, authorization, token, registration and revocation endpoints may use (exact or subdomain; an IP literal,
    /// <c>localhost</c> or <c>*.localhost</c> only by an exact entry). Empty: nothing.
    /// </summary>
    public IReadOnlyList<string> AllowedAuthorizationServerHosts { get; set; } = [];

    /// <summary>The address users reach the web console at; the callback is <c>{PublicBaseUrl}/oauth/mcp/callback</c>. Never derived from a request.</summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>Whether a client may be registered dynamically (RFC 7591). Default <c>false</c>.</summary>
    public bool AllowDynamicRegistration { get; set; }

    /// <summary>Whether the host serves its client ID metadata document and offers it as the client id. Needs a public <c>https</c> address. Default <c>false</c>.</summary>
    public bool AllowClientMetadataDocument { get; set; }

    /// <summary>Path of the client ID metadata document.</summary>
    public const string ClientMetadataPath = "/.well-known/lari-mcp-client.json";

    /// <summary>The address of the metadata document, which is the client id; <c>null</c> when it is off or there is no <c>https</c> <see cref="PublicBaseUrl"/>.</summary>
    public Uri? ClientMetadataUri
        => AllowClientMetadataDocument && CallbackUri is { } callback && callback.Scheme == Uri.UriSchemeHttps
            ? new Uri(callback.AbsoluteUri[..^"/oauth/mcp/callback".Length] + ClientMetadataPath)
            : null;

    /// <summary>Validity of an authorization attempt in minutes (1 to 30).</summary>
    public int AttemptLifetimeMinutes { get; set; } = DefaultAttemptLifetimeMinutes;

    /// <summary>How early before expiry an access token is refreshed, in seconds (0 to 600).</summary>
    public int RefreshSkewSeconds { get; set; } = DefaultRefreshSkewSeconds;

    /// <summary>The fixed callback address, or <c>null</c> when <see cref="PublicBaseUrl"/> is empty or not acceptable.</summary>
    public Uri? CallbackUri
    {
        get
        {
            if (!Uri.TryCreate(PublicBaseUrl?.Trim(), UriKind.Absolute, out var baseUri)
                || !string.IsNullOrEmpty(baseUri.UserInfo) || !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
            {
                return null;
            }

            var loopback = baseUri.IsLoopback;
            if (baseUri.Scheme != Uri.UriSchemeHttps && !(baseUri.Scheme == Uri.UriSchemeHttp && loopback))
            {
                return null;
            }

            return new Uri(baseUri.GetLeftPart(UriPartial.Authority) + baseUri.AbsolutePath.TrimEnd('/') + "/oauth/mcp/callback");
        }
    }

    /// <summary>Reads the options from the configuration; the defaults when it is <c>null</c>.</summary>
    public static McpOAuthOptions Read(IConfiguration? configuration)
    {
        var options = new McpOAuthOptions();
        if (configuration is null)
        {
            return options;
        }

        var section = configuration.GetSection(ConfigurationSection);
        if (bool.TryParse(section["Enabled"], out var enabled))
        {
            options.Enabled = enabled;
        }

        options.AllowedAuthorizationServerHosts = ProviderEndpointPolicy.ReadOperatorHosts(
            section["AllowedAuthorizationServerHosts"],
            section.GetSection("AllowedAuthorizationServerHosts").GetChildren().Select(child => child.Value),
            []);
        options.PublicBaseUrl = section["PublicBaseUrl"]?.Trim() ?? string.Empty;
        if (bool.TryParse(section["AllowDynamicRegistration"], out var dynamic))
        {
            options.AllowDynamicRegistration = dynamic;
        }

        if (bool.TryParse(section["AllowClientMetadataDocument"], out var document))
        {
            options.AllowClientMetadataDocument = document;
        }

        if (int.TryParse(section["AttemptLifetimeMinutes"], out var minutes) && minutes is >= 1 and <= 30)
        {
            options.AttemptLifetimeMinutes = minutes;
        }

        if (int.TryParse(section["RefreshSkewSeconds"], out var skew) && skew is >= 0 and <= 600)
        {
            options.RefreshSkewSeconds = skew;
        }

        return options;
    }
}
