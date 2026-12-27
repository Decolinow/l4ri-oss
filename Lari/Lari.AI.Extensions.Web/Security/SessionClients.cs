using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Http;

namespace Lari.AI.Api.Security;

/// <summary>What the list of signed-in devices keeps and shows about each session.</summary>
internal static class SessionClients
{
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(5);
    private const int MaxRemembered = 10_000;

    // Spares a write on every request; losing it only means one write sooner.
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Written = new(StringComparer.Ordinal);

    public static async ValueTask SeenAsync(IAuthenticationSessionStore sessions, string tokenHash, HttpContext context)
    {
        var now = DateTimeOffset.UtcNow;
        if (Written.TryGetValue(tokenHash, out var last) && now - last < Step)
        {
            return;
        }

        if (Written.Count >= MaxRemembered)
        {
            Written.Clear();
        }

        Written[tokenHash] = now;
        var agent = new string(context.Request.Headers.UserAgent.ToString().Where(character => !char.IsControl(character)).Take(256).ToArray());
        await sessions.DescribeAsync(
            tokenHash, agent.Length == 0 ? null : agent, Network(context.Connection.RemoteIpAddress), now, context.RequestAborted);
    }

    /// <summary>Names a session to its owner without giving out the token or the hash it is stored under.</summary>
    public static string PublicId(string tokenHash)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("session:" + tokenHash)))[..32];

    /// <summary>The first half of the address: enough to recognise a network, not to identify a machine.</summary>
    public static string? Network(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? $"{bytes[0]}.{bytes[1]}.x.x"
            : $"{(bytes[0] << 8) | bytes[1]:x}:{(bytes[2] << 8) | bytes[3]:x}::";
    }
}
