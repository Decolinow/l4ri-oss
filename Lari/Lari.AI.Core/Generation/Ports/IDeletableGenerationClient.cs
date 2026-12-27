using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Optional capability for deleting a finished job previously submitted through <see cref="IAsyncGenerationClient{TRequest, TResult}"/>,
/// with whatever the provider still stores for it (its result included). Deletion is never implied by fetching a result, so a
/// caller deletes only after it has stored what it needs.
/// </summary>
public interface IDeletableGenerationClient
{
    /// <summary>
    /// Asks the provider to delete the job. A job the provider no longer knows counts as deleted, so the call can be repeated.
    /// A job that is still active is left untouched and reported as <see cref="GenerationJobDeletion.JobActive"/>; any other
    /// failure throws.
    /// </summary>
    Task<GenerationJobDeletion> DeleteAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default);
}
