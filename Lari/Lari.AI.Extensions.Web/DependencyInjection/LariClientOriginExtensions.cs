using System.Net;
using IPNetwork = System.Net.IPNetwork;
using Lari.AI.Core.Identity.Auditing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Finds the real client behind a reverse proxy. <c>Lari:Network:TrustedProxies</c> (addresses or CIDR ranges, as a list or a
/// comma-separated string; empty by default) names the peers whose forwarding headers are believed: from any other peer the
/// headers are ignored. <c>Lari:Network:UntrustedProxies</c> (same format) names exceptions inside those ranges, for example the
/// address a node's address translation gives to every outside client. <c>Lari:Network:ClientIpHeader</c> (default <c>X-Forwarded-For</c>) names the header that carries the
/// client address; set another one (for example <c>CF-Connecting-IP</c>) only when the trusted peer itself writes it.
/// </summary>
public static class LariClientOriginExtensions
{
    /// <summary>
    /// Applies the forwarding headers of trusted proxies and records the origin of each request for the audit trail.
    /// <c>AddLariWebApi</c> puts it at the start of the pipeline, so hosts that use it need no call of their own.
    /// </summary>
    /// <exception cref="InvalidOperationException">A trusted or untrusted proxy is not an address or a CIDR range.</exception>
    public static IApplicationBuilder UseLariClientOrigin(this IApplicationBuilder app, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(configuration);

        var networks = ReadNetworks(configuration, "Lari:Network:TrustedProxies");
        var excluded = ReadNetworks(configuration, "Lari:Network:UntrustedProxies");
        if (networks.Count > 0)
        {
            var options = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                ForwardLimit = 1
            };
            var header = configuration["Lari:Network:ClientIpHeader"]?.Trim();
            if (!string.IsNullOrEmpty(header))
            {
                options.ForwardedForHeaderName = header;
            }

            // The defaults trust loopback; only the configured peers are trusted here.
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            foreach (var network in networks)
            {
                options.KnownIPNetworks.Add(network);
            }

            app.UseWhen(
                context => !IsExcluded(context.Connection.RemoteIpAddress, excluded),
                branch => branch.UseForwardedHeaders(options));
        }

        return app.Use((context, next) =>
        {
            var address = context.Connection.RemoteIpAddress;
            if (address is { IsIPv4MappedToIPv6: true })
            {
                address = address.MapToIPv4();
            }

            var agent = context.Request.Headers.UserAgent.ToString();
            SecurityAuditOrigin.Current = new SecurityAuditClient(address?.ToString(), agent.Length == 0 ? null : agent);
            return next(context);
        });
    }

    private static bool IsExcluded(IPAddress? peer, List<IPNetwork> excluded)
    {
        if (peer is { IsIPv4MappedToIPv6: true })
        {
            peer = peer.MapToIPv4();
        }

        return peer is not null && excluded.Exists(network => network.Contains(peer));
    }

    private static List<IPNetwork> ReadNetworks(IConfiguration configuration, string key)
    {
        var section = configuration.GetSection(key);
        var values = section.GetChildren().Select(child => child.Value)
            .Append(section.Value)
            .SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        var networks = new List<IPNetwork>();
        foreach (var value in values)
        {
            var text = value.Contains('/', StringComparison.Ordinal) || !IPAddress.TryParse(value, out var single)
                ? value
                : $"{value}/{(single.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128)}";
            if (!IPNetwork.TryParse(text, out var network))
            {
                throw new InvalidOperationException($"{key} '{value}' is not an IP address or a CIDR range.");
            }

            networks.Add(network);
        }

        return networks;
    }
}

internal sealed class LariClientOriginStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseLariClientOrigin(app.ApplicationServices.GetRequiredService<IConfiguration>());
            next(app);
        };
}
