using System.Net;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Runtime.Security;

namespace Lari.AI.Runtime.Home;

/// <summary>Where a home may be. Used when the address is saved and again each time a connection is opened.</summary>
public static class HomeAddressPolicy
{
    /// <summary>The refusal of an address of the cluster.</summary>
    public const string ClusterRefusal =
        "This address belongs to the cluster Lari runs in. Use the address of Home Assistant on your network.";

    /// <summary>
    /// Why the home may not be at <paramref name="url"/>, resolved to <paramref name="addresses"/>, or <c>null</c>. Loopback,
    /// link-local and metadata addresses are never a home; the cluster is closed except the listed host names; plain http stays
    /// on private networks.
    /// </summary>
    public static string? Refusal(
        Uri url, IReadOnlyCollection<IPAddress> addresses, HomeOptions options, bool allowLoopback = false)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentNullException.ThrowIfNull(options);

        if (addresses.Any(address => (!allowLoopback && IPAddress.IsLoopback(address))
                || (OutboundHttpPolicy.IsBlockedAddress(address) && !OutboundHttpPolicy.IsPrivateNetworkAddress(address))))
        {
            return "This address is not allowed for a home.";
        }

        var host = url.IdnHost.TrimEnd('.');
        if (!options.AllowedClusterHosts.Contains(host, StringComparer.OrdinalIgnoreCase)
            && (host.EndsWith(".svc", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".cluster.local", StringComparison.OrdinalIgnoreCase)
                || InBlockedNetwork(addresses, options)))
        {
            return ClusterRefusal;
        }

        return url.Scheme == Uri.UriSchemeHttp && !addresses.All(OutboundHttpPolicy.IsPrivateNetworkAddress)
            ? "A public address needs https."
            : null;
    }

    // A network that cannot be read throws: a typo must not open the cluster.
    private static bool InBlockedNetwork(IReadOnlyCollection<IPAddress> addresses, HomeOptions options)
    {
        var networks = options.BlockedNetworks.Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => IPNetwork.Parse(text.Trim())).ToArray();
        return addresses.Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
            .Any(address => networks.Any(network => network.Contains(address)));
    }
}
