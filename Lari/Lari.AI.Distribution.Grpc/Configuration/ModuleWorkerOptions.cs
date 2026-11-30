using Lari.AI.Distribution.Domain;

namespace Lari.AI.Distribution.Grpc.Configuration;

/// <summary>
/// Module-plane worker identity and control-plane address, bound from the
/// worker's own <c>distribution-control-plane</c> module parameters. <see cref="ServiceToken"/> must match
/// the <see cref="Domain.DistributionTarget.ServiceToken"/> the control
/// plane has catalogued for (<see cref="Capability"/>,
/// <see cref="TargetName"/>) — this is what lets the control plane verify
/// inbound QueryControlPlane claims and lets this worker verify inbound
/// InvokeModule claims, using the same shared secret both sides already
/// have.
/// </summary>
public sealed class ModuleWorkerOptions
{
    /// <summary>Address of the control plane this worker calls. Not set by default; a query fails until it is configured.</summary>
    public Uri? ControlPlaneEndpoint { get; set; }
    /// <summary>The capability this worker serves. Empty by default.</summary>
    public string Capability { get; set; } = string.Empty;
    /// <summary>This worker's own target name, as catalogued on the control plane; also tags the worker's spans. Empty by default.</summary>
    public string TargetName { get; set; } = string.Empty;

    /// <summary>
    /// Channel-auth mode for calls this worker makes into the control plane. <see cref="DistributionAuthMode.Mtls"/>
    /// requires a client certificate to be presented; the certificate itself
    /// is supplied by the host application through the query client's
    /// certificate provider.
    /// </summary>
    public DistributionAuthMode AuthMode { get; set; } = DistributionAuthMode.ServiceToken;

    /// <summary>The shared secret of this worker's target; verifies inbound claims and signs outbound ones. Empty by default.</summary>
    public string ServiceToken { get; set; } = string.Empty;
    /// <summary>Deadline of each call into the control plane. Default 30 seconds.</summary>
    public TimeSpan CallTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
