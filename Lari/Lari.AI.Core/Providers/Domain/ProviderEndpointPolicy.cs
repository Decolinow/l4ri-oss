using System.Net;
using Lari.AI.Core.Generation.Download;

namespace Lari.AI.Core.Providers.Domain;

/// <summary>
/// One endpoint rule for every provider that sends a credential to a configurable base URL. The host operator owns the
/// list of hosts in host configuration (<c>Lari:Providers:{Name}:AllowedBaseHosts</c>); a tenant may narrow it with
/// <see cref="SafeMediaHostPolicy.Narrow"/> but never widen it.
/// </summary>
public static class ProviderEndpointPolicy
{
    /// <summary>
    /// Validates <paramref name="baseUrl"/> and returns it as a <see cref="Uri"/>. The URL must be absolute, use https and
    /// carry no user info, query or fragment, and its host must be listed by exact name or as a subdomain of a listed
    /// name. An IP literal, <c>localhost</c> or a <c>*.localhost</c> name is accepted only by an exact entry; a suffix
    /// entry never covers it. A rejection throws <see cref="ArgumentException"/> naming the provider and the host and
    /// never any credential.
    /// </summary>
    public static Uri Validate(string? baseUrl, IReadOnlyList<string> allowedHosts, string providerLabel)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerLabel);

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException(
                $"The {providerLabel} BaseUrl{HostSuffix(uri)} must be an absolute https URL without credentials, query or fragment.",
                nameof(baseUrl));
        }

        if (!IsHostAllowed(uri.IdnHost, allowedHosts))
        {
            throw new ArgumentException($"The {providerLabel} BaseUrl host '{uri.Host}' is not in the allowed hosts.", nameof(baseUrl));
        }

        return uri;
    }

    /// <summary>
    /// Validates an endpoint written as <c>host</c>, <c>host:port</c>, <c>host/path</c> or a URL, and returns its host.
    /// The scheme, port and path are ignored for the match, but a scheme other than https and any user info are refused.
    /// The host must be listed like in <see cref="Validate"/> (exact name or subdomain; an IP literal or
    /// <c>localhost</c> only by exact entry). A rejection throws <see cref="ArgumentException"/> naming the provider and
    /// the host, never user info.
    /// </summary>
    public static string ValidateEndpointHost(string? endpoint, IReadOnlyList<string> allowedHosts, string providerLabel)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerLabel);

        var text = endpoint?.Trim() ?? string.Empty;
        var candidate = text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text;
        Uri? uri = null;
        if (text.Length == 0
            || !Uri.TryCreate(candidate, UriKind.Absolute, out uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo)
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new ArgumentException(
                $"The {providerLabel} endpoint{HostSuffix(uri)} must be an https endpoint without credentials.", nameof(endpoint));
        }

        if (!IsHostAllowed(uri.IdnHost, allowedHosts))
        {
            throw new ArgumentException($"The {providerLabel} endpoint host '{uri.Host}' is not in the allowed hosts.", nameof(endpoint));
        }

        return NormalizeHost(uri.IdnHost);
    }

    /// <summary>
    /// True when <paramref name="host"/> equals a listed name or is a subdomain of one. An IP literal, <c>localhost</c> or
    /// a <c>*.localhost</c> name matches only an exact entry.
    /// </summary>
    public static bool IsHostAllowed(string host, IReadOnlyList<string> allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        var name = NormalizeHost(host);
        if (name.Length == 0)
        {
            return false;
        }

        var local = IPAddress.TryParse(name, out _)
            || name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
        return allowedHosts.Any(entry =>
        {
            var listed = NormalizeHost(entry);
            return listed.Length > 0
                && (name.Equals(listed, StringComparison.OrdinalIgnoreCase)
                    || (!local && name.EndsWith("." + listed, StringComparison.OrdinalIgnoreCase)));
        });
    }

    /// <summary>
    /// Reads the operator host list from a comma-separated value and indexed children, falling back to
    /// <paramref name="defaults"/> when neither names a host.
    /// </summary>
    public static IReadOnlyList<string> ReadOperatorHosts(
        string? commaSeparated, IEnumerable<string?>? indexedValues, IReadOnlyList<string> defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        var hosts = SafeMediaHostPolicy.Parse(commaSeparated, indexedValues);
        return hosts.Count > 0 ? hosts : defaults;
    }

    // The host only, never user info, so a rejected value cannot leak a credential into a message.
    private static string HostSuffix(Uri? uri)
        => uri is { IsAbsoluteUri: true } && !string.IsNullOrEmpty(uri.Host) ? $" (host '{uri.Host}')" : string.Empty;

    private static string NormalizeHost(string? host)
        => (host ?? string.Empty).Trim().Trim('[', ']').TrimStart('.').TrimEnd('.');
}
