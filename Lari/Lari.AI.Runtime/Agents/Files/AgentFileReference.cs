namespace Lari.AI.Runtime.Agents.Files;

/// <summary>
/// A file uploaded for a single agent run. The relative path is intentionally
/// rooted below the configured agent working directory so the built-in file
/// tools can read it without receiving a host-specific absolute path. For
/// binary document formats, <see cref="ReadablePath"/> points to the extracted
/// UTF-8 text representation that the file tools should inspect.
/// </summary>
public sealed record AgentFileReference(
    string FileId,
    string FileName,
    string ContentType,
    string RelativePath,
    long SizeBytes,
    long LineCount,
    DateTimeOffset UploadedAt,
    string? ReadablePath = null);
