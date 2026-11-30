using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Optional capability of a generation client: submit a job, check it, and fetch its result in three separate
/// calls, so a paid job survives a restart of the caller. A caller discovers it with
/// <c>client as IAsyncGenerationClient&lt;TRequest, TResult&gt;</c>, like <see cref="IImageToVideoGenerationClient"/>.
/// <para>
/// The caller persists the whole <see cref="GenerationJobHandle"/> and passes it back unchanged. The client keeps
/// no state between calls: a new instance can check and fetch a job submitted by another instance. Core holds no
/// polling loop; the caller decides when to ask again.
/// </para>
/// </summary>
/// <typeparam name="TRequest">The request type of the synchronous client.</typeparam>
/// <typeparam name="TResult">The result type of the synchronous client.</typeparam>
public interface IAsyncGenerationClient<in TRequest, TResult>
{
    /// <summary>
    /// Submits the job and returns its handle. <paramref name="idempotencyKey"/> is forwarded only by providers
    /// that support one and ignored by the others.
    /// </summary>
    Task<GenerationJobHandle> SubmitAsync(
        TRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default);

    /// <summary>Checks the job once. Any non-terminal provider state is <see cref="GenerationJobState.InProgress"/>.</summary>
    Task<GenerationJobStatus> GetStatusAsync(
        GenerationJobHandle handle,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the result of a completed job. Throws <see cref="InvalidOperationException"/> when the job is not
    /// <see cref="GenerationJobState.Completed"/>.
    /// </summary>
    Task<TResult> GetResultAsync(
        GenerationJobHandle handle,
        CancellationToken cancellationToken = default);
}
