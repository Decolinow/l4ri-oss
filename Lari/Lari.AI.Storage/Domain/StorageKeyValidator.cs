namespace Lari.AI.Storage.Domain;

/// <summary>
/// Shared key-safety boundary for every <see cref="Ports.IObjectStorage"/>
/// provider: keys must be non-empty, relative, namespace-safe
/// strings; rooted paths (including Windows drive-prefixed paths on non-Windows
/// hosts) and <c>.</c>/<c>..</c> traversal segments are rejected with
/// <see cref="ArgumentException"/>. Keys are normalized to forward-slash form
/// so providers (and emulator mappings) share one canonical shape.
/// </summary>
/// <remarks>
/// Providers layer their own rules on top: <c>storage-local</c> adds
/// filesystem-only checks (reserved device names, illegal filename characters,
/// trailing dot/space segments, its sidecar/temp suffix) because it maps keys
/// to disk paths; cloud providers keep only this boundary because object keys
/// are opaque in S3/GCS/Azure Blob.
/// </remarks>
public static class StorageKeyValidator
{
    /// <summary>
    /// Validates <paramref name="key"/> and returns the normalized forward-slash
    /// form (backslashes converted, no leading/trailing slash added).
    /// </summary>
    public static string Validate(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (HasWindowsDrivePrefix(key)
            || key.StartsWith('/')
            || key.StartsWith('\\')
            || Path.IsPathRooted(key))
        {
            throw new ArgumentException($"Storage key '{key}' is not a safe relative path.", nameof(key));
        }

        var normalized = key.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new ArgumentException($"Storage key '{key}' is not a safe relative path.", nameof(key));
        }

        // No blanket key.Contains("..") check — only a literal "." or ".." path
        // segment is a traversal; embedded double-dots like "na..me.bin"
        // are benign and must be accepted.
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                throw new ArgumentException($"Storage key '{key}' contains invalid path segment '{segment}'.", nameof(key));
            }
        }

        return normalized;
    }

    private static bool HasWindowsDrivePrefix(string key)
        => key.Length >= 2
           && (key[0] is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
           && key[1] == ':';
}
