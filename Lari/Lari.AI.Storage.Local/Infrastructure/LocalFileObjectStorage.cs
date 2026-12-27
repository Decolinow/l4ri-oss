using System.Text.Json;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Storage.Local.Infrastructure;

/// <summary>
/// Default in-disk <see cref="IObjectStorage"/> implementation. Keys map to
/// safe relative paths under <see cref="LocalStorageOptions.RootPath"/>.
/// Writes are atomic. A JSON sidecar
/// (<c>&lt;key&gt;.lari.json</c>) preserves <c>FileName</c> and
/// <c>ContentType</c> metadata.
/// </summary>
public sealed class LocalFileObjectStorage : IObjectStorage, IObjectStorageStatistics
{
    /// <summary>Name of the provider: <c>storage-local</c>.</summary>
    public const string ProviderNameValue = "storage-local";
    private const string SidecarExtension = ".lari.json";
    private const string TempExtension = ".tmp";
    private static readonly char[] PortableInvalidFileNameCharacters = ['<', '>', ':', '"', '|', '?', '*'];

    /// <summary>Windows-reserved device names, reserved with or without extension.</summary>
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "CONIN$", "CONOUT$"
    };

    private static readonly EnumerationOptions WalkOptions = new()
    {
        RecurseSubdirectories = true,
        // Links (symbolic links, junctions) under the root are never followed.
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    private readonly string _rootPath;
    private readonly long _maxBufferedReadBytes;

    /// <summary>Creates the provider over the root directory of the options.</summary>
    public LocalFileObjectStorage(IOptions<LocalStorageOptions> options)
    {
        _rootPath = Path.GetFullPath(options.Value.RootPath);
        _maxBufferedReadBytes = options.Value.MaxBufferedReadBytes;
        Directory.CreateDirectory(_rootPath);
    }

    /// <inheritdoc />
    public string ProviderName => ProviderNameValue;

    /// <inheritdoc />
    public async Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolvePath(obj.Key);

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        await WriteObjectAsync(
            fullPath,
            (tempPath, ct) => File.WriteAllBytesAsync(tempPath, obj.Content, ct),
            obj.FileName,
            obj.ContentType,
            cancellationToken).ConfigureAwait(false);

        return obj.Key;
    }

    /// <summary>
    /// Streamed write: copies <paramref name="content"/> to the target
    /// via a unique temp file and atomic move — the same durability guarantees
    /// as the byte[] path, without materializing the object in memory. The
    /// caller-owned <paramref name="sizeBytes"/> is informational; reads derive
    /// the authoritative length from the stored bytes (consistent with
    /// <see cref="PutAsync(StoredObject, CancellationToken)"/>).
    /// </summary>
    public async Task<string> PutAsync(
        Stream content,
        string key,
        string contentType,
        long sizeBytes,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        var fullPath = ResolvePath(key);

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        await WriteObjectAsync(
            fullPath,
            async (tempPath, ct) =>
            {
                await using var tempStream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true);
                await content.CopyToAsync(tempStream, ct).ConfigureAwait(false);
            },
            fileName,
            contentType,
            cancellationToken).ConfigureAwait(false);

        return key;
    }

    /// <summary>
    /// Streamed read: returns a live <see cref="FileStream"/> over the
    /// stored file instead of materializing it, or <c>null</c> for a missing
    /// key. Writes are atomic (temp + move), so the target path is only ever
    /// a complete object; <see cref="FileShare.Read"/> allows concurrent readers.
    /// </summary>
    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolvePath(key);

        try
        {
            // One step: a file deleted between a check and the open is a missing key, not an error.
            return Task.FromResult<Stream?>(new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 81920,
                useAsync: true));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult<Stream?>(null);
        }
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenReadAsync(string key, long offset, long? length, CancellationToken cancellationToken)
    {
        ObjectStorageRanges.Validate(offset, length);
        var stream = await OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
        return stream is null ? null : await ObjectStorageRanges.SliceAsync(stream, offset, length, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolvePath(key);
        var sidecarPath = fullPath + SidecarExtension;

        if (!File.Exists(fullPath))
        {
            return null;
        }

        var length = new FileInfo(fullPath).Length;
        if (length > _maxBufferedReadBytes)
        {
            throw new InvalidOperationException(
                $"Object '{key}' is {length} bytes, over the limit of {_maxBufferedReadBytes} bytes for reading it into memory; open it as a stream instead.");
        }

        byte[] content;
        try
        {
            content = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        var (fileName, contentType) = await ReadSidecarAsync(sidecarPath, cancellationToken);

        return new StoredObject(key, content, contentType, content.LongLength, fileName);
    }

    /// <summary>
    /// Reads the type, size and file name from the sidecar and the file length, without opening the content.
    /// </summary>
    public async Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolvePath(key);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        var (fileName, contentType) = await ReadSidecarAsync(fullPath + SidecarExtension, cancellationToken);
        try
        {
            return new StoredObjectInfo(key, contentType, new FileInfo(fullPath).Length, fileName);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolvePath(key);
        var sidecarPath = fullPath + SidecarExtension;

        var existed = File.Exists(fullPath);
        if (existed)
        {
            // The sidecar goes first: a reader never sees metadata that outlives its object, and a put of the same key
            // that lands in between writes a fresh sidecar of its own.
            File.Delete(sidecarPath);
            File.Delete(fullPath);
        }

        return Task.FromResult(existed);
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(File.Exists(ResolvePath(key)));
    }

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
    {
        var keys = EnumerateObjectFiles(prefix)
            .Where(path => !path.EndsWith(SidecarExtension, StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.EndsWith(TempExtension, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(_rootPath, path).Replace('\\', '/'))
            .Where(relative => string.IsNullOrEmpty(prefix) || relative.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(relative => relative, StringComparer.Ordinal)
            .ToArray();

        return Task.FromResult<IReadOnlyCollection<string>>(keys);
    }

    /// <summary>
    /// Counts the data files under <paramref name="prefix"/> and their sizes in one directory walk; the sidecar and temporary files are the
    /// provider's own bookkeeping and are not objects. Stops after <paramref name="maxObjects"/> files and says so.
    /// </summary>
    public Task<ObjectStorageStatistics> GetStatisticsAsync(string? prefix, int maxObjects, CancellationToken cancellationToken = default)
    {
        long files = 0, bytes = 0;
        var truncated = false;
        foreach (var path in EnumerateObjectFiles(prefix))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (path.EndsWith(SidecarExtension, StringComparison.OrdinalIgnoreCase) || path.EndsWith(TempExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(prefix)
                && !Path.GetRelativePath(_rootPath, path).Replace('\\', '/').StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (files >= maxObjects)
            {
                truncated = true;
                break;
            }

            try
            {
                bytes += new FileInfo(path).Length;
                files++;
            }
            catch (FileNotFoundException)
            {
                // Deleted while walking: not an object any more.
            }
        }

        return Task.FromResult(new ObjectStorageStatistics(files, bytes, truncated));
    }

    /// <summary>
    /// Takes the first two data files of the root (the sidecar and temp files are not objects) so a layout marker
    /// that sorts first is followed by one more, without sorting the whole tree.
    /// </summary>
    public Task<string?> FindAnyObjectKeyAsync(string? excludeKey = null, CancellationToken cancellationToken = default)
    {
        var key = EnumerateObjectFiles(null)
            .Where(path => !path.EndsWith(SidecarExtension, StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.EndsWith(TempExtension, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(_rootPath, path).Replace('\\', '/'))
            .Where(relative => !string.Equals(relative, excludeKey, StringComparison.Ordinal))
            .FirstOrDefault();
        return Task.FromResult(key);
    }

    /// <summary>
    /// Validates the key and returns its full path, refusing a key whose existing path crosses a link (a symbolic link or a
    /// junction), so nothing under the root can lead outside it.
    /// </summary>
    private string ResolvePath(string key)
    {
        var fullPath = Path.Combine(_rootPath, ValidateKey(key));
        RefuseLinks(fullPath, key);
        return fullPath;
    }

    private void RefuseLinks(string fullPath, string key)
    {
        var current = _rootPath;
        var relative = Path.GetRelativePath(_rootPath, fullPath);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsLink(current))
            {
                throw new ArgumentException($"Storage key '{key}' goes through a link, which is not followed.", nameof(key));
            }
        }

        if (IsLink(fullPath + SidecarExtension))
        {
            throw new ArgumentException($"Storage key '{key}' has a link as its metadata file, which is not followed.", nameof(key));
        }
    }

    private static bool IsLink(string path)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        return info.Exists && info.LinkTarget is not null;
    }

    /// <summary>
    /// Enumerates the files that can match <paramref name="prefix"/>, starting at the folder the prefix names (its text up to the
    /// last slash) instead of the whole root, never entering a link. The caller still filters by the full text of the prefix.
    /// </summary>
    private IEnumerable<string> EnumerateObjectFiles(string? prefix)
    {
        var start = _rootPath;
        if (!string.IsNullOrEmpty(prefix))
        {
            var normalized = prefix.Replace('\\', '/');
            var slash = normalized.LastIndexOf('/');
            if (slash >= 0)
            {
                var folder = normalized[..slash];
                var candidate = Path.GetFullPath(Path.Combine(_rootPath, folder.Replace('/', Path.DirectorySeparatorChar)));
                var inside = candidate.StartsWith(_rootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || string.Equals(candidate, _rootPath, StringComparison.Ordinal);
                if (!inside || Path.IsPathRooted(folder) || !Directory.Exists(candidate))
                {
                    return [];
                }

                if (IsLinkChain(candidate))
                {
                    return [];
                }

                start = candidate;
            }
        }

        return Directory.EnumerateFiles(start, "*", WalkOptions);
    }

    private bool IsLinkChain(string folder)
    {
        var current = _rootPath;
        foreach (var segment in Path.GetRelativePath(_rootPath, folder).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsLink(current))
            {
                return true;
            }
        }

        return false;
    }

    private string ValidateKey(string key)
    {
        // Shared boundary (null/whitespace, rooted paths, empty keys,
        // "."/".." traversal segments), normalized to forward slashes.
        var normalized = StorageKeyValidator.Validate(key);
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Filesystem-only rules on top of the shared boundary. The
        // final segment must not collide with the provider's reserved
        // sidecar/temp namespace.
        var lastSegment = segments[^1];
        if (lastSegment.EndsWith(SidecarExtension, StringComparison.OrdinalIgnoreCase)
            || lastSegment.EndsWith(TempExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Storage key '{key}' is not a safe relative path.", nameof(key));
        }

        foreach (var segment in segments)
        {
            if (HasInvalidFileNameCharacter(segment)
                || segment.EndsWith('.')
                || segment.EndsWith(' ')
                || IsReservedDeviceName(segment))
            {
                throw new ArgumentException($"Storage key '{key}' contains invalid path segment '{segment}'.", nameof(key));
            }
        }

        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }

    private static bool HasInvalidFileNameCharacter(string segment)
        => segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
           || segment.IndexOfAny(PortableInvalidFileNameCharacters) >= 0
           || segment.Any(char.IsControl);

    private static bool IsReservedDeviceName(string segment)
    {
        var baseName = segment;
        var dotIndex = segment.IndexOf('.');
        if (dotIndex > 0)
        {
            baseName = segment[..dotIndex];
        }

        return ReservedDeviceNames.Contains(baseName);
    }

    /// <summary>
    /// Writes an object and its sidecar so that a failure while the bytes are produced (a full disk, a broken source stream, a
    /// cancellation) changes nothing: both are staged in unique temp files in the target folder first, then the sidecar is moved
    /// over its target and the object after it. A failed move of the sidecar leaves the previous object untouched; on any failure
    /// the temp files are removed so no phantom ".tmp" key lingers.
    /// </summary>
    private static async Task WriteObjectAsync(
        string targetPath,
        Func<string, CancellationToken, Task> stageContent,
        string? fileName,
        string contentType,
        CancellationToken cancellationToken)
    {
        var contentTemp = CreateTempPath(targetPath);
        var sidecarPath = targetPath + SidecarExtension;
        var sidecarTemp = CreateTempPath(sidecarPath);
        try
        {
            await stageContent(contentTemp, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(
                sidecarTemp,
                JsonSerializer.Serialize(new LocalStorageSidecar(fileName, contentType)),
                cancellationToken).ConfigureAwait(false);

            await MoveWithRetryAsync(sidecarTemp, sidecarPath, cancellationToken).ConfigureAwait(false);
            await MoveWithRetryAsync(contentTemp, targetPath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(contentTemp);
            TryDelete(sidecarTemp);
            throw;
        }
    }

    private static async Task<(string? FileName, string ContentType)> ReadSidecarAsync(
        string sidecarPath, CancellationToken cancellationToken)
    {
        var fileName = (string?)null;
        var contentType = "application/octet-stream";

        if (File.Exists(sidecarPath))
        {
            try
            {
                var sidecarJson = await File.ReadAllTextAsync(sidecarPath, cancellationToken);
                var sidecar = JsonSerializer.Deserialize<LocalStorageSidecar>(sidecarJson);
                if (sidecar is not null)
                {
                    fileName = sidecar.FileName;
                    contentType = sidecar.ContentType;
                }
            }
            catch (JsonException)
            {
                // Corrupt/partial sidecar: fall back to defaults instead of surfacing the error.
            }
            catch (IOException)
            {
                // Transient read failure on a sidecar being rewritten — same fallback.
            }
        }

        return (fileName, contentType);
    }

    private static string CreateTempPath(string targetPath)
        => targetPath + "." + Guid.NewGuid().ToString("N") + TempExtension;

    /// <summary>
    /// Move-over-replace of the destination. Concurrent writers to the same key
    /// use their own unique temp file (no shared temp-path race), but two
    /// simultaneous overwrite-moves to the same destination can still transiently
    /// fail on Windows (UnauthorizedAccessException/IOException) while one move
    /// holds the target open — retry briefly rather than surface that race.
    /// </summary>
    private static async Task MoveWithRetryAsync(string sourcePath, string targetPath, CancellationToken cancellationToken)
    {
        const int maxAttempts = 10;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, targetPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts)
            {
                await Task.Delay(10 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of a temp file; the next write is unaffected.
        }
    }
}
