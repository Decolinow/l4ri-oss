using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Persistence of the metadata and access records of run artifacts (<see cref="RunArtifactRecord"/>). It holds no file content:
/// the bytes stay in the host's file store, and this port never depends on a storage provider.
/// </summary>
public interface IRunArtifactStore
{
    /// <summary>Stores the records. A record for a (tenant, run, file) that already exists is left as it is, so a retry is harmless.</summary>
    ValueTask AddRangeAsync(IReadOnlyList<RunArtifactRecord> records, CancellationToken cancellationToken = default);

    /// <summary>The artifacts of one run of one tenant, oldest first. A run of another tenant returns an empty list.</summary>
    ValueTask<IReadOnlyList<RunArtifactRecord>> ListByRunAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default);

    /// <summary>One artifact of a run, or <c>null</c> when that file id was not recorded for that tenant and run.</summary>
    ValueTask<RunArtifactRecord?> GetAsync(string tenantId, AgentRunId runId, string fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the records of the runs of <paramref name="tenantId"/>, for a deleted conversation. It removes the records only; the file bytes
    /// stay in the host's file store. Returns how many records were removed.
    /// </summary>
    /// <remarks>A default member that removes nothing, so a third-party store compiles; the shipped stores override it.</remarks>
    ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>Deletes the records created before <paramref name="createdBefore"/> and returns how many were removed.</summary>
    ValueTask<int> RemoveCreatedBeforeAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken = default);
}
