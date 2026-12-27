namespace Lari.AI.Core.Generation.Domain;

/// <summary>The state of a provider-side generation job. Any non-terminal provider state is <see cref="InProgress"/>.</summary>
public enum GenerationJobState
{
    /// <summary>The job was accepted and has not finished.</summary>
    InProgress,

    /// <summary>The job finished and its result can be fetched.</summary>
    Completed,

    /// <summary>The job ended without a result.</summary>
    Failed
}

/// <summary>
/// What a caller keeps to find a submitted job again after a restart. The caller persists the whole handle and
/// passes it back unchanged.
/// </summary>
/// <param name="ProviderRequestId">The provider's identifier of the job.</param>
/// <param name="ProviderName">The provider that owns the job.</param>
/// <param name="ModelId">The model the job was submitted to.</param>
/// <param name="ProviderData">
/// What the provider needs to resume, for example status and result URLs or the requested duration. It never
/// holds a secret, but it may hold signed URLs: callers must not log it.
/// </param>
public sealed record GenerationJobHandle(
    string ProviderRequestId,
    string ProviderName,
    string? ModelId = null,
    IReadOnlyDictionary<string, string>? ProviderData = null);

/// <summary>The outcome of one status check.</summary>
/// <param name="State">The state of the job.</param>
/// <param name="FailureCode">A provider failure code, set when <paramref name="State"/> is <see cref="GenerationJobState.Failed"/>.</param>
/// <param name="FailureMessage">A short, bounded failure description.</param>
/// <param name="Note">Free text from the provider, for example a progress note.</param>
public sealed record GenerationJobStatus(
    GenerationJobState State,
    string? FailureCode = null,
    string? FailureMessage = null,
    string? Note = null);

/// <summary>Outcome of <see cref="Ports.IDeletableGenerationClient.DeleteAsync"/>.</summary>
public enum GenerationJobDeletion
{
    /// <summary>The provider no longer holds the job.</summary>
    Deleted,

    /// <summary>The provider refused because the job has not ended; nothing was deleted.</summary>
    JobActive
}
