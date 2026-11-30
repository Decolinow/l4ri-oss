using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Optional capability for cancelling a job previously submitted through <see cref="IAsyncGenerationClient{TRequest, TResult}"/>.
/// Callers should still treat cancellation as best-effort because a provider may have completed the job concurrently.
/// </summary>
public interface ICancelableGenerationClient
{
    /// <summary>Asks the provider to cancel the job.</summary>
    Task CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default);
}
