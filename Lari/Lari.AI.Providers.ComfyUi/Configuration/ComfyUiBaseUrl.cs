using System.Net;
using System.Net.Sockets;

namespace Lari.AI.Providers.ComfyUi.Configuration;

/// <summary>
/// Validates and normalizes the BaseUrl of a ComfyUI server. The server has no authentication of its own, so plain
/// http is accepted only for loopback and private hosts, link-local, carrier-grade NAT (100.64.0.0/10, which holds the
/// Alibaba metadata address 100.100.100.200) and cloud-metadata addresses are always refused, an IPv6 literal that embeds
/// an IPv4 address (IPv4-mapped, NAT64, 6to4, Teredo, ISATAP) is judged by the IPv4 address it carries, and the URL
/// carries no credentials, query or fragment. A host name is checked by name only (no DNS lookup): keep
/// the network policy in front of the server as the second barrier. A host name with dots (for example the in-cluster
/// Service name <c>comfyui.media.svc</c>) is not private by name, so plain http to it is refused unless the host
/// operator lists that exact name in <see cref="ComfyUiHostPolicy.PrivateHostNames"/>; the connection then checks the
/// resolved addresses (see <c>ComfyUiHttpHandler</c>).
/// </summary>
public static class ComfyUiBaseUrl
{
    private static readonly string[] MetadataHosts =
        ["metadata", "metadata.google.internal", "instance-data", "metadata.azure.com"];

    /// <summary>Parses <paramref name="value"/> or throws <see cref="ArgumentException"/>.</summary>
    public static Uri Parse(string? value) => Parse(value, null);

    /// <summary>Parses <paramref name="value"/> with the operator's private host names, or throws <see cref="ArgumentException"/>.</summary>
    /// <param name="value">The URL text.</param>
    /// <param name="privateHostNames">Exact host names the operator allows over plain http, or <see langword="null"/> for none.</param>
    public static Uri Parse(string? value, IReadOnlyCollection<string>? privateHostNames)
        => TryParse(value, out var uri, out var error, privateHostNames) ? uri! : throw new ArgumentException(error, nameof(value));

    /// <summary>
    /// Validates <paramref name="value"/> without throwing. The value must be an absolute http or https URL without
    /// credentials, query or fragment; a link-local, carrier-grade NAT or multicast address and a cloud-metadata name or
    /// address are always refused; plain http is accepted only for loopback and private hosts; the path may not contain dot segments.
    /// </summary>
    /// <param name="value">The URL text; surrounding whitespace is ignored.</param>
    /// <param name="uri">On success, the normalized URL: the host without brackets or a trailing dot, the same port, and a path that always ends with <c>/</c>. Otherwise <see langword="null"/>.</param>
    /// <param name="error">On failure, the reason the URL was refused; <see cref="string.Empty"/> on success.</param>
    /// <returns><see langword="true"/> when the URL is acceptable.</returns>
    public static bool TryParse(string? value, out Uri? uri, out string error)
        => TryParse(value, out uri, out error, null);

    /// <summary>
    /// Validates <paramref name="value"/> like <see cref="TryParse(string?, out Uri?, out string)"/>, and also accepts plain
    /// http to a host whose exact name (case-insensitive, no wildcard, no IP literal) is in <paramref name="privateHostNames"/>.
    /// A link-local or metadata host stays refused whatever the list says.
    /// </summary>
    /// <param name="value">The URL text; surrounding whitespace is ignored.</param>
    /// <param name="uri">On success, the normalized URL. Otherwise <see langword="null"/>.</param>
    /// <param name="error">On failure, the reason the URL was refused; <see cref="string.Empty"/> on success.</param>
    /// <param name="privateHostNames">Exact host names the operator allows over plain http, or <see langword="null"/> for none.</param>
    /// <returns><see langword="true"/> when the URL is acceptable.</returns>
    public static bool TryParse(string? value, out Uri? uri, out string error, IReadOnlyCollection<string>? privateHostNames)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed))
        {
            error = "The ComfyUI BaseUrl must be an absolute URL.";
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            error = "The ComfyUI BaseUrl must use http or https.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
        {
            error = "The ComfyUI BaseUrl must not carry credentials, a query or a fragment.";
            return false;
        }

        var host = parsed.IdnHost.Trim('[', ']').TrimEnd('.');
        if (host.Length == 0 || IsForbiddenHost(host))
        {
            error = "The ComfyUI BaseUrl points to a link-local or metadata address, which is never allowed.";
            return false;
        }

        if (parsed.Scheme == Uri.UriSchemeHttp && !IsPrivateHost(host) && !IsListed(host, privateHostNames))
        {
            error = "Plain http is allowed only for loopback and private network hosts and for host names the operator lists in PrivateHostNames; use https otherwise.";
            return false;
        }

        var path = parsed.AbsolutePath.TrimEnd('/');
        if (path.Split('/').Any(segment => segment is "." or ".."))
        {
            error = "The ComfyUI BaseUrl path must not contain dot segments.";
            return false;
        }

        var builder = new UriBuilder(parsed.Scheme, host, parsed.Port) { Path = path.Length == 0 ? "/" : path + "/" };
        uri = builder.Uri;
        error = string.Empty;
        return true;
    }

    /// <summary>True when both URLs have the same scheme, host, port and path prefix.</summary>
    public static bool IsSameBase(Uri left, Uri right)
        => left.Scheme == right.Scheme
            && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase)
            && left.Port == right.Port
            && string.Equals(left.AbsolutePath, right.AbsolutePath, StringComparison.Ordinal);

    /// <summary>A stable key of the server, used to share one concurrency limit per host.</summary>
    public static string HostKey(Uri baseUrl) => $"{baseUrl.Scheme}://{baseUrl.IdnHost.ToLowerInvariant()}:{baseUrl.Port}";

    private static bool IsForbiddenHost(string host)
    {
        if (MetadataHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var address))
        {
            return false;
        }

        return IsForbiddenAddress(address);
    }

    /// <summary>True for a link-local, carrier-grade NAT, multicast, unspecified or cloud-metadata address (after unwrapping an embedded IPv4 address).</summary>
    internal static bool IsForbiddenAddress(IPAddress address)
    {
        address = Unwrap(address);
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return (b[0] == 169 && b[1] == 254)
                || b[0] == 0
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || b[0] >= 224;
        }

        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        // fd00:ec2::254 is the EC2 IPv6 metadata address.
        return address.Equals(IPAddress.Parse("fd00:ec2::254"));
    }

    /// <summary>
    /// Normalizes one <see cref="ComfyUiHostPolicy.PrivateHostNames"/> entry: a plain DNS name, lower-cased, without a
    /// trailing dot. A wildcard, an IP literal, a port, a scheme, a path or a metadata name is refused.
    /// </summary>
    /// <param name="entry">The configured text.</param>
    /// <param name="name">On success, the normalized name.</param>
    /// <returns><see langword="true"/> when the entry is an exact host name that may be listed.</returns>
    internal static bool TryNormalizeHostName(string? entry, out string name)
    {
        name = string.Empty;
        var candidate = entry?.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(candidate)
            || candidate.Length > 253
            || IPAddress.TryParse(candidate, out _)
            || MetadataHosts.Contains(candidate, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var label in candidate.Split('.'))
        {
            if (label.Length is 0 or > 63
                || label[0] == '-'
                || label[^1] == '-'
                || !label.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return false;
            }
        }

        name = candidate;
        return true;
    }

    private static bool IsListed(string host, IReadOnlyCollection<string>? privateHostNames)
        => privateHostNames is { Count: > 0 }
            && TryNormalizeHostName(host, out var normalized)
            && privateHostNames.Any(entry => TryNormalizeHostName(entry, out var listed) && listed == normalized);

    /// <summary>
    /// True when <paramref name="address"/> is loopback or private (10/8, 172.16/12, 192.168/16, fc00::/7) and not a
    /// forbidden address. An embedded IPv4 address is judged as the IPv4 address it carries.
    /// </summary>
    internal static bool IsPrivateAddress(IPAddress address)
    {
        address = Unwrap(address);
        if (IsForbiddenAddress(address))
        {
            return false;
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168);
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 && (address.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }

    /// <summary>
    /// Returns the IPv4 address an IPv6 literal carries (IPv4-mapped, IPv4-compatible, NAT64 <c>64:ff9b::/96</c>, 6to4
    /// <c>2002::/16</c>, Teredo <c>2001::/32</c> and ISATAP), so the range checks judge the real destination.
    /// </summary>
    internal static IPAddress Unwrap(IPAddress address)
    {
        for (var depth = 0; depth < 3 && address.AddressFamily == AddressFamily.InterNetworkV6; depth++)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                return address.MapToIPv4();
            }

            var b = address.GetAddressBytes();
            var upperZero = b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0;
            if (upperZero && !address.Equals(IPAddress.IPv6Any) && !address.Equals(IPAddress.IPv6Loopback))
            {
                address = new IPAddress(b.AsSpan(12, 4));
            }
            else if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0)
            {
                address = new IPAddress(b.AsSpan(12, 4));
            }
            else if (b[0] == 0x20 && b[1] == 0x02)
            {
                address = new IPAddress(b.AsSpan(2, 4));
            }
            else if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
            {
                address = new IPAddress([(byte)(b[12] ^ 0xFF), (byte)(b[13] ^ 0xFF), (byte)(b[14] ^ 0xFF), (byte)(b[15] ^ 0xFF)]);
            }
            else if ((b[8] is 0x00 or 0x02) && b[9] == 0x00 && b[10] == 0x5E && b[11] == 0xFE)
            {
                address = new IPAddress(b.AsSpan(12, 4));
            }
            else
            {
                return address;
            }
        }

        return address;
    }

    private static bool IsPrivateHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var address))
        {
            // A single-label name (a container or service name) cannot be on the public internet.
            return !host.Contains('.');
        }

        address = Unwrap(address);
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168);
        }

        // Unique local addresses (fc00::/7).
        return (address.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }
}
