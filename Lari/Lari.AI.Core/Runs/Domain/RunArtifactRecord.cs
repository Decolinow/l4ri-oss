namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// The metadata and access record of one file a run produced as an artifact. The bytes live in the host's file store under
/// <see cref="FileId"/>; this record says which run, tenant and user the file belongs to, so a download is decided by the
/// record and the run's own access rule, never by a file id the caller supplies.
/// </summary>
/// <param name="TenantId">The tenant of the run. Every read is scoped by it.</param>
/// <param name="RunId">The run that produced the file.</param>
/// <param name="FileId">The id of the stored file.</param>
/// <param name="Name">The file name as the CLI wrote it (display only).</param>
/// <param name="WorkspacePath">The path inside the attempt workspace the file was collected from.</param>
/// <param name="Bytes">The size of the stored content.</param>
/// <param name="Sha256">The SHA-256 of the stored content, upper-case hex.</param>
/// <param name="OwnerUserId">The user the file was stored for (the run's owner); it is how the store reads the file back.</param>
/// <param name="SessionId">The chat session the file is attached to, when the run had one.</param>
/// <param name="CreatedAt">When the file was collected.</param>
public sealed record RunArtifactRecord(
    string TenantId,
    AgentRunId RunId,
    string FileId,
    string Name,
    string WorkspacePath,
    long Bytes,
    string Sha256,
    string OwnerUserId,
    string? SessionId,
    DateTimeOffset CreatedAt);
