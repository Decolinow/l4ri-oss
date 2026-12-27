using System.Text;
using System.Text.Json;
using Lari.AI.Runtime.Shared.Files;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Files;

/// <summary>
/// Stores uploaded agent files below the configured workspace root.
/// Tenant and user hashes keep the path safe and prevent one user from
/// resolving another user's upload even when a file id is guessed.
/// </summary>
public sealed class LocalAgentFileStore : IAgentFileStore
{
    private const string MetadataExtension = ".lari.json";
    private const string ReadableContentSuffix = ".extracted.txt";
    private const string TemporaryExtension = ".tmp";

    private readonly IAgentWorkspaceDirectory _workspaceDirectory;
    private readonly TimeSpan _retention;
    private readonly TimeProvider _clock;
    private readonly ILogger<LocalAgentFileStore>? _logger;

    /// <summary>
    /// Creates the store over the working directory, or the workspace when one is given; files are kept for <paramref name="retention"/>.
    /// </summary>
    public LocalAgentFileStore(
        string? workingDirectory = null,
        TimeSpan? retention = null,
        TimeProvider? clock = null,
        ILogger<LocalAgentFileStore>? logger = null,
        IAgentWorkspaceDirectory? workspaceDirectory = null)
    {
        _workspaceDirectory = workspaceDirectory
            ?? new LocalAgentWorkspaceDirectory(
                workingDirectory ?? Directory.GetCurrentDirectory());
        _retention = retention ?? TimeSpan.FromHours(24);
        if (_retention <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(retention),
                "Retention must be greater than zero.");
        }

        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<AgentFileReference> SaveAsync(
        Stream content,
        string fileName,
        string? contentType,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("A file name is required.", nameof(fileName));
        }

        var fileId = Guid.CreateVersion7().ToString("N");
        var safeExtension = NormalizeExtension(Path.GetExtension(fileName));
        var directory = GetStagingDirectory(tenantId, userId);
        Directory.CreateDirectory(directory);

        var dataPath = Path.Combine(directory, fileId + safeExtension);
        var temporaryPath = dataPath + "." + Guid.NewGuid().ToString("N") + TemporaryExtension;
        long sizeBytes = 0;
        var metadataWritten = false;
        try
        {
            await using (var output = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    sizeBytes += read;
                }
            }

            File.Move(temporaryPath, dataPath);
            var reference = new AgentFileReference(
                fileId,
                Path.GetFileName(fileName),
                string.IsNullOrWhiteSpace(contentType)
                    ? "application/octet-stream"
                    : contentType.Trim(),
                ToRelativePath(dataPath, _workspaceDirectory.RootDirectory),
                sizeBytes,
                0,
                _clock.GetUtcNow());

            await WriteMetadataAsync(
                GetMetadataPath(directory, fileId),
                reference,
                cancellationToken);
            metadataWritten = true;
            return reference;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            if (!metadataWritten && File.Exists(dataPath))
            {
                File.Delete(dataPath);
            }
        }
    }

    /// <inheritdoc />
    public async Task<AgentFileReference?> GetAsync(
        string fileId,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default,
        string? sessionId = null)
    {
        var located = await FindAsync(
            fileId,
            tenantId,
            userId,
            sessionId,
            cancellationToken);
        return located?.Reference;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentFileReference>> ListSessionAsync(
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        var directory = GetSessionDirectory(tenantId, userId, sessionId);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var files = new List<AgentFileReference>();
        foreach (var path in Directory.EnumerateFiles(directory, "*" + MetadataExtension))
        {
            // FindAsync applies the same checks as a read by id, so only files that can be opened are listed.
            var fileId = Path.GetFileName(path)[..^MetadataExtension.Length];
            if (await FindAsync(fileId, tenantId, userId, sessionId, cancellationToken) is { } located)
            {
                files.Add(located.Reference);
            }
        }

        return [.. files.OrderBy(file => file.UploadedAt)];
    }

    /// <inheritdoc />
    public async Task<AgentFileReference?> AttachToSessionAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("A session id is required.", nameof(sessionId));
        }

        var located = await FindAsync(
            fileId,
            tenantId,
            userId,
            sessionId,
            cancellationToken,
            includeStagingFallback: true);
        if (located is null)
        {
            return null;
        }

        var targetDirectory = GetSessionDirectory(tenantId, userId, sessionId);
        if (string.Equals(located.Directory, targetDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return located.Reference;
        }

        var sessionRoot = _workspaceDirectory.GetSessionDirectory(
            tenantId,
            userId,
            sessionId);
        return await MoveAsync(located, targetDirectory, sessionRoot, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AgentFileReference?> DetachFromSessionAsync(
        string fileId,
        string tenantId,
        string userId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("A session id is required.", nameof(sessionId));
        }

        // Only the session's own directory is searched: a file the session does not hold is left where it is.
        var located = await FindAsync(fileId, tenantId, userId, sessionId, cancellationToken);
        return located is null
            ? null
            : await MoveAsync(located, GetStagingDirectory(tenantId, userId), _workspaceDirectory.RootDirectory, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AgentFileReference?> UpdateLineCountAsync(
        string fileId,
        string tenantId,
        string userId,
        long lineCount,
        CancellationToken cancellationToken = default,
        string? sessionId = null)
    {
        if (lineCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lineCount));
        }

        var located = await FindAsync(
            fileId,
            tenantId,
            userId,
            sessionId,
            cancellationToken);
        if (located is null)
        {
            return null;
        }

        var updated = located.Reference with { LineCount = lineCount };
        await WriteMetadataAsync(
            GetMetadataPath(located.Directory, updated.FileId),
            updated,
            cancellationToken);
        return updated;
    }

    /// <inheritdoc />
    public async Task<AgentFileReference?> SaveReadableContentAsync(
        string fileId,
        string tenantId,
        string userId,
        string content,
        CancellationToken cancellationToken = default,
        string? sessionId = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var located = await FindAsync(
            fileId,
            tenantId,
            userId,
            sessionId,
            cancellationToken);
        if (located is null)
        {
            return null;
        }

        var directory = located.Directory;
        var current = located.Reference;
        var readablePath = GetReadableDataPath(directory, current.FileId);
        await WriteTextAtomicallyAsync(readablePath, content, cancellationToken);

        var updated = current with
        {
            ReadablePath = ToRelativePath(readablePath, located.ReferenceRoot)
        };
        try
        {
            await WriteMetadataAsync(
                GetMetadataPath(directory, current.FileId),
                updated,
                cancellationToken);
            return updated;
        }
        catch
        {
            try
            {
                if (File.Exists(readablePath))
                {
                    File.Delete(readablePath);
                }
            }
            catch (Exception cleanupException)
            {
                _logger?.LogWarning(
                    cleanupException,
                    "Could not remove an orphaned extracted agent file {Path}.",
                    readablePath);
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async Task<string?> ReadTextAsync(
        string fileId,
        string tenantId,
        string userId,
        int maxCharacters,
        CancellationToken cancellationToken = default,
        string? sessionId = null)
    {
        var located = await FindAsync(fileId, tenantId, userId, sessionId, cancellationToken);
        if (located is null)
        {
            return null;
        }

        var readablePath = GetReadableDataPath(located.Directory, located.Reference.FileId);
        if (!File.Exists(readablePath))
        {
            if (!AgentFileText.IsTextual(located.Reference.ContentType, located.Reference.FileName))
            {
                return null;
            }

            readablePath = GetSafeDataPath(located.Directory, located.Reference);
        }

        await using var stream = new FileStream(readablePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await AgentFileText.ReadAsync(stream, maxCharacters, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenReadAsync(
        string fileId,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default,
        string? sessionId = null)
    {
        var located = await FindAsync(
            fileId,
            tenantId,
            userId,
            sessionId,
            cancellationToken);
        if (located is null)
        {
            return null;
        }

        var dataPath = GetSafeDataPath(located.Directory, located.Reference);
        return new FileStream(
            dataPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(
        string fileId,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default,
        string? sessionId = null)
    {
        var located = await FindAsync(
            fileId,
            tenantId,
            userId,
            sessionId,
            cancellationToken);
        if (located is null)
        {
            return false;
        }

        var reference = located.Reference;
        var directory = located.Directory;
        var dataPath = GetSafeDataPath(directory, reference);
        var readablePath = GetReadableDataPath(directory, reference.FileId);
        var metadataPath = GetMetadataPath(directory, reference.FileId);
        var existed = File.Exists(dataPath)
            || File.Exists(readablePath)
            || File.Exists(metadataPath);
        if (File.Exists(dataPath)) File.Delete(dataPath);
        if (File.Exists(readablePath)) File.Delete(readablePath);
        if (File.Exists(metadataPath)) File.Delete(metadataPath);
        return existed;
    }

    /// <inheritdoc />
    public async Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_workspaceDirectory.RootDirectory))
        {
            return 0;
        }

        var cutoff = _clock.GetUtcNow() - _retention;
        var deleted = 0;
        foreach (var metadataPath in Directory.EnumerateFiles(
                     _workspaceDirectory.RootDirectory,
                     "*" + MetadataExtension,
                     SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (File.GetLastWriteTimeUtc(metadataPath) >= cutoff.UtcDateTime)
                {
                    continue;
                }

                var reference = await ReadMetadataAsync(metadataPath, cancellationToken);
                if (reference is not null)
                {
                    var directory = Path.GetDirectoryName(metadataPath)!;
                    SharedFolder.TryDelete(GetSafeDataPath(directory, reference));
                    SharedFolder.TryDelete(GetReadableDataPath(directory, reference.FileId));
                }

                // The metadata goes last and counts: a replica that lost the race for it sees the file gone and counts nothing.
                if (SharedFolder.TryDelete(metadataPath, cutoff.UtcDateTime)) deleted++;
            }
            catch (Exception exception) when (SharedFolder.IsAlreadyGone(exception))
            {
                // Another replica's cleanup pass won the race.
            }
            catch (IOException exception)
            {
                _logger?.LogWarning(exception, "Could not remove expired agent upload {Path}.", metadataPath);
            }
            catch (UnauthorizedAccessException exception)
            {
                _logger?.LogWarning(exception, "Could not remove expired agent upload {Path}.", metadataPath);
            }
        }

        return deleted;
    }

    private string GetStagingDirectory(string tenantId, string userId)
        => _workspaceDirectory.GetStagingDirectory(tenantId, userId);

    private string GetSessionDirectory(
        string tenantId,
        string userId,
        string? sessionId)
        => Path.Combine(
            _workspaceDirectory.GetSessionDirectory(tenantId, userId, sessionId),
            "uploads");

    private static string ToRelativePath(string fullPath, string rootDirectory)
        => Path.GetRelativePath(rootDirectory, fullPath)
            .Replace(Path.DirectorySeparatorChar, '/');

    private sealed record LocatedFile(
        AgentFileReference Reference,
        string Directory,
        string ReferenceRoot);

    // Moves the data, the readable text and the metadata; paths in the reference are relative to referenceRoot.
    private async Task<AgentFileReference> MoveAsync(
        LocatedFile located,
        string targetDirectory,
        string referenceRoot,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetDirectory);
        var sourceDataPath = GetSafeDataPath(located.Directory, located.Reference);
        var targetDataPath = GetSafeDataPath(targetDirectory, located.Reference);
        var sourceReadablePath = GetReadableDataPath(located.Directory, located.Reference.FileId);
        var targetReadablePath = GetReadableDataPath(targetDirectory, located.Reference.FileId);

        File.Move(sourceDataPath, targetDataPath, overwrite: true);
        if (File.Exists(sourceReadablePath))
        {
            File.Move(sourceReadablePath, targetReadablePath, overwrite: true);
        }

        var moved = located.Reference with
        {
            RelativePath = ToRelativePath(targetDataPath, referenceRoot),
            ReadablePath = File.Exists(targetReadablePath)
                ? ToRelativePath(targetReadablePath, referenceRoot)
                : null
        };
        var targetMetadataPath = GetMetadataPath(targetDirectory, moved.FileId);
        await WriteMetadataAsync(targetMetadataPath, moved, cancellationToken);

        var sourceMetadataPath = GetMetadataPath(located.Directory, moved.FileId);
        if (File.Exists(sourceMetadataPath))
        {
            File.Delete(sourceMetadataPath);
        }

        return moved;
    }

    private async Task<LocatedFile?> FindAsync(
        string fileId,
        string tenantId,
        string userId,
        string? sessionId,
        CancellationToken cancellationToken,
        bool includeStagingFallback = false)
    {
        if (!Guid.TryParse(fileId, out var parsedId))
        {
            return null;
        }

        var normalizedFileId = parsedId.ToString("N");
        var directories = new List<string>();
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            directories.Add(GetSessionDirectory(tenantId, userId, sessionId));
        }

        if (string.IsNullOrWhiteSpace(sessionId) || includeStagingFallback)
        {
            directories.Add(GetStagingDirectory(tenantId, userId));
        }

        foreach (var directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var metadataPath = GetMetadataPath(directory, normalizedFileId);
            if (!File.Exists(metadataPath))
            {
                continue;
            }

            AgentFileReference? reference;
            try
            {
                await using var metadata = new FileStream(
                    metadataPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 4096,
                    options: FileOptions.Asynchronous | FileOptions.SequentialScan);
                reference = await JsonSerializer.DeserializeAsync<AgentFileReference>(
                    metadata,
                    cancellationToken: cancellationToken);
            }
            catch (JsonException)
            {
                continue;
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            if (reference is null
                || !string.Equals(reference.FileId, normalizedFileId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var dataPath = GetSafeDataPath(directory, reference);
            if (!File.Exists(dataPath))
            {
                continue;
            }

            if (reference.ReadablePath is not null
                && !File.Exists(GetReadableDataPath(directory, reference.FileId)))
            {
                reference = reference with { ReadablePath = null };
            }

            var referenceRoot = string.IsNullOrWhiteSpace(sessionId)
                || string.Equals(
                    directory,
                    GetStagingDirectory(tenantId, userId),
                    StringComparison.OrdinalIgnoreCase)
                ? _workspaceDirectory.RootDirectory
                : _workspaceDirectory.GetSessionDirectory(tenantId, userId, sessionId);
            return new LocatedFile(reference, directory, referenceRoot);
        }

        return null;
    }

    private static string GetMetadataPath(string directory, string fileId)
        => Path.Combine(directory, fileId + MetadataExtension);

    private static string GetSafeDataPath(string directory, AgentFileReference reference)
    {
        var extension = NormalizeExtension(Path.GetExtension(reference.FileName));
        var path = Path.GetFullPath(Path.Combine(directory, reference.FileId + extension));
        var relative = Path.GetRelativePath(directory, path);
        if (relative.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            throw new InvalidOperationException("The generated agent file path escaped its upload directory.");
        }

        return path;
    }

    private static string GetReadableDataPath(string directory, string fileId)
    {
        var path = Path.GetFullPath(
            Path.Combine(directory, fileId + ReadableContentSuffix));
        var relative = Path.GetRelativePath(directory, path);
        if (relative.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            throw new InvalidOperationException(
                "The generated extracted agent file path escaped its upload directory.");
        }

        return path;
    }

    private async Task WriteMetadataAsync(
        string metadataPath,
        AgentFileReference reference,
        CancellationToken cancellationToken)
    {
        var temporaryPath = metadataPath + "." + Guid.NewGuid().ToString("N") + TemporaryExtension;
        try
        {
            await using (var output = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(output, reference, cancellationToken: cancellationToken);
            }

            File.Move(temporaryPath, metadataPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static async Task WriteTextAtomicallyAsync(
        string fullPath,
        string content,
        CancellationToken cancellationToken)
    {
        var temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N") + TemporaryExtension;
        try
        {
            await File.WriteAllTextAsync(
                temporaryPath,
                content,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);
            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static async Task<AgentFileReference?> ReadMetadataAsync(
        string metadataPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var input = File.OpenRead(metadataPath);
            return await JsonSerializer.DeserializeAsync<AgentFileReference>(
                input,
                cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return ".bin";
        var normalized = extension.Trim().ToLowerInvariant();
        if (normalized.Length > 16
            || normalized.Any(character => !(char.IsLetterOrDigit(character) || character == '.'))
            || !normalized.StartsWith(".", StringComparison.Ordinal))
        {
            return ".bin";
        }

        return normalized;
    }

}
