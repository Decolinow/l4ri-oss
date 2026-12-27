using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Grpc.Diagnostics;
using Lari.AI.Distribution.Grpc.Protos;
using Lari.AI.Distribution.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Distribution.Grpc.Application;

/// <summary>
/// Module-plane side <see cref="IControlPlaneQueryClient"/>: dials the
/// fixed control-plane endpoint configured for this worker
/// (<see cref="ModuleWorkerOptions.ControlPlaneEndpoint"/>) — a worker
/// always talks to exactly one control plane, unlike the reverse dispatch
/// direction where the caller resolves among many targets. When
/// <see cref="ModuleWorkerOptions.AuthMode"/> is
/// <see cref="DistributionAuthMode.Mtls"/>, the channel is
/// built to present the client certificate resolved through
/// the client certificate provider, and every call carries the
/// certificate in the standard <c>X-Forwarded-Client-Cert</c> header. Each
/// call is traced with a client-side span tagged with this worker's own
/// <see cref="ModuleWorkerOptions.TargetName"/>.
/// </summary>
public sealed class GrpcControlPlaneQueryClient : IControlPlaneQueryClient, IDisposable
{
    private const string ForwardedClientCertHeader = "x-forwarded-client-cert";

    private readonly ModuleWorkerOptions _options;
    private readonly Func<X509Certificate2?>? _clientCertificateProvider;
    private readonly Lazy<GrpcChannel> _channel;
    private readonly DistributionTransportOptions _transportOptions;

    /// <summary>Creates the client. The channel is built lazily on the first call, so a missing endpoint or certificate surfaces then, not here.</summary>
    /// <param name="options">The worker options (control-plane endpoint, auth mode, call timeout, target name).</param>
    /// <param name="channelFactory">Builds the channel for the endpoint; replaces the default channel, including the client certificate handling, when set.</param>
    /// <param name="clientCertificateProvider">Supplies the client certificate for <see cref="DistributionAuthMode.Mtls"/>; none when <see langword="null"/>.</param>
    /// <param name="transportOptions">The message size limits of the channel; the 4 MiB defaults when <see langword="null"/>.</param>
    public GrpcControlPlaneQueryClient(
        IOptions<ModuleWorkerOptions> options,
        Func<Uri, GrpcChannel>? channelFactory = null,
        Func<X509Certificate2?>? clientCertificateProvider = null,
        IOptions<DistributionTransportOptions>? transportOptions = null)
    {
        _options = options.Value;
        _transportOptions = transportOptions?.Value ?? new DistributionTransportOptions();
        _clientCertificateProvider = clientCertificateProvider;
        _channel = new Lazy<GrpcChannel>(() =>
        {
            if (_options.ControlPlaneEndpoint is null)
            {
                throw new InvalidOperationException(
                    "ModuleWorkerOptions.ControlPlaneEndpoint must be configured before querying the control plane.");
            }

            var clientCertificate = ResolveClientCertificate();
            if (channelFactory is not null)
            {
                return channelFactory(_options.ControlPlaneEndpoint);
            }

            var (address, channelOptions) = GrpcChannelTarget.Resolve(_options.ControlPlaneEndpoint, _transportOptions);
            if (clientCertificate is null)
            {
                return GrpcChannel.ForAddress(address, channelOptions);
            }

            var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    ClientCertificates = new X509CertificateCollection { clientCertificate },
                },
            };

            channelOptions.HttpHandler = handler;
            return GrpcChannel.ForAddress(address, channelOptions);
        });
    }

    internal GrpcChannelOptions CreateChannelOptions() => GrpcModuleInvocationClient.CreateChannelOptions(_transportOptions);

    /// <inheritdoc/>
    /// <remarks>Sends one unary call under a client span with a deadline of <see cref="ModuleWorkerOptions.CallTimeout"/>; there is no retry. Throws <see cref="ArgumentNullException"/> when <paramref name="request"/> is <see langword="null"/>, and <see cref="InvalidOperationException"/> when no control-plane endpoint is configured or, in mTLS mode, no client certificate is available. A transport or server failure is rethrown after being tagged on the span.</remarks>
    public async Task<ControlPlaneQueryResponse> QueryAsync(
        ControlPlaneQueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var activity = DistributionDiagnostics.StartControlPlaneQuery(
            _options.TargetName, request.Capability, request.QueryName);

        try
        {
            var client = new ControlPlaneQuery.ControlPlaneQueryClient(_channel.Value);
            var response = await client.QueryAsync(
                request.ToProto(), CreateChannelMetadata(), DateTime.UtcNow.Add(_options.CallTimeout), cancellationToken);
            return response.ToContract();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetTag("error", true);
            activity?.SetTag("error.message", ex.Message);
            throw;
        }
    }

    private X509Certificate2? ResolveClientCertificate()
    {
        if (_options.AuthMode != DistributionAuthMode.Mtls)
        {
            return null;
        }

        var certificate = _clientCertificateProvider?.Invoke();
        if (certificate is null)
        {
            throw new InvalidOperationException(
                "Module worker AuthMode is Mtls but no client certificate is configured. " +
                "Register a client certificate provider on GrpcControlPlaneQueryClient or switch AuthMode to ServiceToken.");
        }

        return certificate;
    }

    private Metadata? CreateChannelMetadata()
    {
        if (_options.AuthMode != DistributionAuthMode.Mtls)
        {
            return null;
        }

        var certificate = _clientCertificateProvider?.Invoke();
        return certificate is null
            ? null
            : new Metadata { { ForwardedClientCertHeader, Convert.ToBase64String(certificate.RawData) } };
    }

    /// <summary>Disposes the channel when one was created. Does not throw.</summary>
    public void Dispose()
    {
        if (_channel.IsValueCreated)
        {
            _channel.Value.Dispose();
        }
    }
}
