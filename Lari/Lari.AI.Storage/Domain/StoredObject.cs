using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Domain;

/// <summary>
/// A single stored object (blob) exchanged through <c>IObjectStorage</c>.
/// <c>Key</c> is a caller-owned opaque identifier (e.g. the channel media key
/// <c>lari-media/&lt;guid&gt;</c>); providers treat it as a relative,
/// namespace-safe key and must reject keys that would escape the provider's
/// root (path traversal). <c>Content</c> is an in-memory <c>byte[]</c> for
/// small/medium objects; stream-based put/get (<see cref="IObjectStorage.PutAsync(Stream, string, string, long, string?, CancellationToken)"/>
/// and <see cref="IObjectStorage.OpenReadAsync(string, CancellationToken)"/>) is
/// the bounded-memory path for large objects.
/// </summary>
public sealed record StoredObject(
    string Key,
    byte[] Content,
    string ContentType,
    long SizeBytes,
    string? FileName = null);
