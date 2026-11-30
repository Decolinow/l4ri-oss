using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Lari.AI.Distribution.Grpc.Configuration;
using Microsoft.AspNetCore.Http;

namespace Lari.AI.Distribution.Grpc.Security;

/// <summary>
/// Layer-1 mTLS channel auth:
/// enforces that every inbound <c>InvokeModule</c>/<c>QueryControlPlane</c>
/// call presents a client certificate the host trusts, before any handler
/// runs. The peer certificate is taken from the real TLS handshake, falling
/// back to the standard <c>X-Forwarded-Client-Cert</c> header (base64 DER)
/// for deployments where a service mesh terminates mTLS and forwards the
/// verified identity to the workload. The header is honored only when the
/// direct peer address is inside
/// <see cref="DistributionTransportOptions.TrustedProxyAddresses"/>; with no
/// trusted proxy configured it is ignored, so a caller reaching the workload
/// directly cannot spoof an identity. Rejected calls fail with
/// <see cref="StatusCode.Unauthenticated"/>.
/// </summary>
public sealed class MtlsChannelAuthInterceptor : Interceptor
{
    private readonly IMtlsClientCertificateValidator _validator;
    private readonly IReadOnlyList<IPNetwork> _trustedProxies;

    /// <summary>Creates the interceptor. Trusted proxy entries that are blank or cannot be parsed are ignored.</summary>
    /// <param name="validator">Decides whether the presented certificate is trusted.</param>
    /// <param name="options">Supplies <see cref="DistributionTransportOptions.TrustedProxyAddresses"/>, read once here.</param>
    public MtlsChannelAuthInterceptor(
        IMtlsClientCertificateValidator validator, DistributionTransportOptions options)
    {
        _validator = validator;
        _trustedProxies = ParseTrustedProxies(options.TrustedProxyAddresses);
    }

    /// <inheritdoc/>
    /// <remarks>Checks the client certificate before the call continues; throws <see cref="RpcException"/> with <see cref="StatusCode.Unauthenticated"/> when none is trusted.</remarks>
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        VerifyClientCertificateOrThrow(context);
        return await continuation(request, context).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Checks the client certificate before the call continues; throws <see cref="RpcException"/> with <see cref="StatusCode.Unauthenticated"/> when none is trusted.</remarks>
    public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        VerifyClientCertificateOrThrow(context);
        await continuation(request, responseStream, context).ConfigureAwait(false);
    }

    private void VerifyClientCertificateOrThrow(ServerCallContext context)
    {
        var httpContext = context.GetHttpContext();
        var certificate = httpContext.Connection.ClientCertificate
            ?? (IsTrustedProxy(httpContext.Connection.RemoteIpAddress)
                ? ReadForwardedCertificate(httpContext.Request.Headers)
                : null);

        if (!_validator.Validate(certificate))
        {
            throw new RpcException(new Status(
                StatusCode.Unauthenticated,
                "mTLS channel authentication failed: no trusted client certificate was presented."));
        }
    }

    private bool IsTrustedProxy(IPAddress? remoteAddress)
    {
        if (remoteAddress is null || _trustedProxies.Count == 0)
        {
            return false;
        }

        if (remoteAddress.IsIPv4MappedToIPv6)
        {
            remoteAddress = remoteAddress.MapToIPv4();
        }

        foreach (var network in _trustedProxies)
        {
            if (network.Contains(remoteAddress))
            {
                return true;
            }
        }

        return false;
    }

    private static List<IPNetwork> ParseTrustedProxies(IReadOnlyList<string> entries)
    {
        var networks = new List<IPNetwork>();
        foreach (var raw in entries)
        {
            var entry = raw?.Trim();
            if (string.IsNullOrEmpty(entry))
            {
                continue;
            }

            if (IPNetwork.TryParse(entry, out var network))
            {
                networks.Add(network);
            }
            else if (IPAddress.TryParse(entry, out var address))
            {
                if (address.IsIPv4MappedToIPv6)
                {
                    address = address.MapToIPv4();
                }

                networks.Add(new IPNetwork(
                    address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128));
            }
            else
            {
                throw new InvalidOperationException(
                    $"Distribution gRPC TrustedProxyAddresses entry '{entry}' is not an IP address or CIDR range.");
            }
        }

        return networks;
    }

    private static X509Certificate2? ReadForwardedCertificate(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue("x-forwarded-client-cert", out var value) || string.IsNullOrWhiteSpace(value.ToString()))
        {
            return null;
        }

        try
        {
            return X509CertificateLoader.LoadCertificate(Convert.FromBase64String(value.ToString()));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
