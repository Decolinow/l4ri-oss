using System.Net;
using Lari.AI.Core.Providers.Domain;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Configuration;

/// <summary>
/// Resolves and validates the Graph API base address and request timeout of <see cref="WhatsAppOptions"/> against the
/// shared provider endpoint policy. Used both when the typed client is created and at start-up validation, so a rejected
/// host fails before any request carries the access token.
/// </summary>
public static class WhatsAppGraphEndpoint
{
    /// <summary>Provider label (<c>WhatsApp</c>) used in endpoint policy error messages.</summary>
    public const string ProviderLabel = "WhatsApp";

    /// <summary>Default Graph API base address.</summary>
    public const string DefaultBaseUrl = "https://graph.facebook.com/";

    /// <summary>Default request timeout in seconds.</summary>
    public const int DefaultTimeoutSeconds = 15;

    /// <summary>Largest accepted <see cref="WhatsAppOptions.RequestTimeoutSeconds"/>.</summary>
    public const int MaxTimeoutSeconds = 300;

    /// <summary>
    /// Returns the validated base address (always ending in <c>/</c>). Throws <see cref="ArgumentException"/> with a
    /// message that names the host and never a credential when the address is not accepted.
    /// </summary>
    public static Uri ResolveBaseAddress(WhatsAppOptions options, WhatsAppHostPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(policy);

        var baseUrl = string.IsNullOrWhiteSpace(options.GraphApiBaseUrl) ? DefaultBaseUrl : options.GraphApiBaseUrl.Trim();

        Uri uri;
        if (policy.AllowInsecureLoopback
            && Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttp
            && IsLoopbackHost(parsed))
        {
            // The shared policy only knows https: check the same address as https (so every other rule and the exact
            // host entry still apply), then keep the http address the operator asked for.
            ProviderEndpointPolicy.Validate(
                new UriBuilder(parsed) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.ToString(),
                policy.AllowedBaseHosts,
                ProviderLabel);
            uri = parsed;
        }
        else
        {
            uri = ProviderEndpointPolicy.Validate(baseUrl, policy.AllowedBaseHosts, ProviderLabel);
        }

        // A relative request path ("v23.0/...") only resolves under a base that ends in a slash.
        return uri.AbsolutePath.EndsWith('/') ? uri : new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
    }

    /// <summary>Returns the validated request timeout. Throws <see cref="ArgumentException"/> outside 1 to <see cref="MaxTimeoutSeconds"/>.</summary>
    public static TimeSpan ResolveTimeout(WhatsAppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.RequestTimeoutSeconds is < 1 or > MaxTimeoutSeconds)
        {
            throw new ArgumentException(
                $"The WhatsApp RequestTimeoutSeconds must be between 1 and {MaxTimeoutSeconds} seconds (got {options.RequestTimeoutSeconds}).");
        }

        return TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
    }

    private static bool IsLoopbackHost(Uri uri)
    {
        var host = uri.IdnHost.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
    }
}

/// <summary>Fails start-up when the Graph API base address or timeout is not accepted.</summary>
internal sealed class WhatsAppGraphEndpointValidator(IOptions<WhatsAppHostPolicy> policy) : IValidateOptions<WhatsAppOptions>
{
    public ValidateOptionsResult Validate(string? name, WhatsAppOptions options)
    {
        var failures = new List<string>();
        try
        {
            WhatsAppGraphEndpoint.ResolveBaseAddress(options, policy.Value);
        }
        catch (ArgumentException exception)
        {
            failures.Add(exception.Message);
        }

        try
        {
            WhatsAppGraphEndpoint.ResolveTimeout(options);
        }
        catch (ArgumentException exception)
        {
            failures.Add(exception.Message);
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
