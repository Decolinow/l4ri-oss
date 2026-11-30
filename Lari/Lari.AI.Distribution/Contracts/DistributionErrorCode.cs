namespace Lari.AI.Distribution.Contracts;

/// <summary>Stable error codes surfaced on a failed <see cref="ModuleInvocationResponse"/>/<see cref="ControlPlaneQueryResponse"/>.</summary>
public static class DistributionErrorCode
{
    /// <summary>No handler is registered for the requested capability.</summary>
    public const string CapabilityNotFound = "capability-not-found";
    /// <summary>The request is malformed or conflicts with the registration state (for example a duplicate handler registration).</summary>
    public const string InvalidRequest = "invalid-request";
    /// <summary>The tenant's binding or the capability default names a target that is not registered.</summary>
    public const string TargetNotFound = "target-not-found";
    /// <summary>The claimed tenant is not bound to the calling target for that capability.</summary>
    public const string TenantNotBound = "tenant-not-bound";
    /// <summary>The channel credential or the tenant claim could not be authenticated.</summary>
    public const string AuthenticationFailed = "authentication-failed";
    /// <summary>The payload exceeds the size the transport accepts.</summary>
    public const string PayloadTooLarge = "payload-too-large";
}
