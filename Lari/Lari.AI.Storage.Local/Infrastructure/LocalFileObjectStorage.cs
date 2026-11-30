using System.Text.Json;
using Lari.AI.Storage.Domain;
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

    private readonly string _rootPath;

    /// <summary>Creates the provider over the root directory of the options.</summary>
    public LocalFileObjectStorage(IOptions<LocalStorageOptions> options)
    {
        _rootPath = Path.GetFullPath(options.Value.RootPath);
        Directory.CreateDirectory(_rootPath);
    }

    /// <inheritdoc />
    public string ProviderName => ProviderNameValue;

    /// <inheritdoc />
    public async Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        var relativePath = ValidateKey(obj.Key);
        var fullPath = Path.Combine(_rootPath, relativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        await WriteAllBytesAtomicAsync(fullPath, obj.Content, cancellationToken);
        await WriteSidecarAsync(fullPath, obj.FileName, obj.ContentType, cancellationToken);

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

        var relativePath = ValidateKey(key);
        var fullPath = Path.Combine(_rootPath, relativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        await WriteStreamAtomicAsync(fullPath, content, cancellationToken);
        await WriteSidecarAsync(fullPath, fileName, contentType, cancellationToken);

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
        var relativePath = ValidateKey(key);
        var fullPath = Path.Combine(_rootPath, relativePath);

        if (!File.Exists(fullPath))
        {
            return Task.FromResult<Stream?>(null);
        }

        return Task.FromResult<Stream?>(new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true));
    }

    /// <inheritdoc />
    public async Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var relativePath = ValidateKey(key);
        var fullPath = Path.Combine(_rootPath, relativePath);
        var sidecarPath = fullPath + SidecarExtension;

        if (!File.Exists(fullPath))
        {
            return null;
        }

        var content = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        var (fileName, contentType) = await ReadSidecarAsync(sidecarPath, cancellationToken);

        return new StoredObject(key, content, contentType, content.LongLength, fileName);
    }

    /// <summary>
    /// Reads the type, size and file name from the sidecar and the file length, without opening the content.
    /// </summary>
    public async Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
    {
        var relativePath = ValidateKey(key);
        var fullPath = Path.Combine(_rootPath, relativePath);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        var (fileName, contentType) = await ReadSidecarAsync(fullPath + SidecarExtension, cancellationToken);
        return new StoredObjectInfo(key, contentType, new FileInfo(fullPath).Length, fileName);
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var relativePath = ValidateKey(key);
        var fullPath = Path.Combine(_rootPath, relativePath);
        var sidecarPath = fullPath + SidecarExtension;

        var existed = File.Exists(fullPath);
        if (existed)
        {
            File.Delete(fullPath);
            if (File.Exists(sidecarPath))
            {
                File.Delete(sidecarPath);
            }
        }

        return Task.FromResult(existed);
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        var relativePath = ValidateKey(key);
        var fullPath = Path.Combine(_rootPath, relativePath);
        return Task.FromResult(File.Exists(fullPath));
    }

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
    {
        var keys = Directory
            .EnumerateFiles(_rootPath, "*", SearchOption.AllDirectories)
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
        foreach (var path in Directory.EnumerateFiles(_rootPath, "*", SearchOption.AllDirectories))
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
        var key = Directory
            .EnumerateFiles(_rootPath, "*", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith(SidecarExtension, StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.EndsWith(TempExtension, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(_rootPath, path).Replace('\\', '/'))
            .Where(relative => !string.Equals(relative, excludeKey, StringComparison.Ordinal))
            .FirstOrDefault();
        return Task.FromResult(key);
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
    /// Atomic write: a per-write unique temp file in the target directory, then
    /// a move over the target. A fixed temp path was shared by all concurrent
    /// writers, racing/breaking on Windows. On failure the temp file is
    /// cleaned up so no phantom ".tmp" key can linger.
    /// </summary>
    private static async Task WriteAllBytesAtomicAsync(string targetPath, byte[] content, CancellationToken cancellationToken)
    {
        var tempPath = CreateTempPath(targetPath);
        try
        {
            await File.WriteAllBytesAsync(tempPath, content, cancellationToken).ConfigureAwait(false);
            await MoveWithRetryAsync(tempPath, targetPath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Atomic streamed write: copies the caller's stream into a unique
    /// temp file in the target directory, then moves it over the target. On any
    /// failure (including cancellation) the temp file is cleaned up so no
    /// phantom ".tmp" key can linger.
    /// </summary>
    private static async Task WriteStreamAtomicAsync(string targetPath, Stream content, CancellationToken cancellationToken)
    {
        var tempPath = CreateTempPath(targetPath);
        try
        {
            await using (var tempStream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                await content.CopyToAsync(tempStream, cancellationToken).ConfigureAwait(false);
            }

            await MoveWithRetryAsync(tempPath, targetPath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(tempPath);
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

    private async Task WriteSidecarAsync(string fullPath, string? fileName, string contentType, CancellationToken cancellationToken)
    {
        var sidecarPath = fullPath + SidecarExtension;
        var sidecarJson = JsonSerializer.Serialize(new LocalStorageSidecar(fileName, contentType));
        await WriteAllTextAtomicAsync(sidecarPath, sidecarJson, cancellationToken);
    }

    private static async Task WriteAllTextAtomicAsync(string targetPath, string content, CancellationToken cancellationToken)
    {
        var tempPath = CreateTempPath(targetPath);
        try
        {
            await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);
            await MoveWithRetryAsync(tempPath, targetPath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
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
