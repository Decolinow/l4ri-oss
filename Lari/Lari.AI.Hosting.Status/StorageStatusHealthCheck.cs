using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Lari.AI.Hosting.Status;

/// <summary>
/// Probe of the host default object storage provider: one <c>ExistsAsync</c> of a key that is never written. It proves that the
/// provider is reachable and that its credentials work with one cheap call and no write. The provider name in the result is
/// the stable module name (<c>storage-local</c>, <c>aws-s3</c>), not an endpoint.
/// </summary>
internal sealed class StorageStatusHealthCheck(Func<StorageProbeTarget?> provider, TimeSpan? timeout = null)
    : StatusProbeCheck("Object storage", timeout ?? DefaultTimeout)
{
    /// <summary>A key that no code writes.</summary>
    internal const string ProbeKey = "lari-status-probe-missing";

    protected override async Task<string?> ProbeAsync(CancellationToken cancellationToken)
    {
        var storage = provider() ?? throw new ProviderMissingException();
        await storage.ExistsAsync(ProbeKey, cancellationToken);
        return $"Provider {storage.ProviderName}";
    }

    protected override HealthCheckResult Failure(Exception exception)
        => exception is ProviderMissingException
            ? HealthCheckResult.Unhealthy("The storage provider is not registered")
            : base.Failure(exception);

    private sealed class ProviderMissingException : Exception;
}

/// <summary>
/// What the storage probe needs from a provider: its stable module name and one existence check. The probe does not take the
/// provider object itself, so it stays outside the storage layout (BasePath and tenant segment) it must never write through.
/// </summary>
internal sealed record StorageProbeTarget(string ProviderName, Func<string, CancellationToken, Task<bool>> ExistsAsync)
{
    /// <summary>The target of a registered provider, or <see langword="null"/> when there is none.</summary>
    internal static StorageProbeTarget? From(Lari.AI.Storage.Ports.IObjectStorage? storage)
        => storage is null ? null : new StorageProbeTarget(storage.ProviderName, storage.ExistsAsync);
}
