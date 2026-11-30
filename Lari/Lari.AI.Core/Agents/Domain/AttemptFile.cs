namespace Lari.AI.Core.Agents.Domain;

/// <summary>A file an execution attempt received or produced: its store id, display name, workspace path, size and full SHA-256.</summary>
public sealed record AttemptFile(string FileId, string Name, string Path, long Bytes, string Sha256);

/// <summary>A file an attempt left behind that was not kept, with the reason (a fixed phrase, never file content).</summary>
public sealed record SkippedAttemptFile(string Name, string Reason);
