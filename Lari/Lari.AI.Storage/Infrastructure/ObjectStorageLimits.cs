using Lari.AI.Storage.Domain;

namespace Lari.AI.Storage.Infrastructure;

/// <summary>
/// The bounds a provider applies to what it holds in memory: the keys of one listing and the bytes of one
/// <c>GetAsync</c>. Over a bound the call fails with <see cref="InvalidOperationException"/>; it never returns a part.
/// </summary>
public static class ObjectStorageLimits
{
    /// <summary>
    /// The prefix a provider may list: <c>null</c> or empty lists everything; anything else has to be a safe relative
    /// key and is returned in its forward-slash form (<see cref="StorageKeyValidator.Validate"/>).
    /// </summary>
    public static string? ValidatePrefix(string? prefix)
        => string.IsNullOrEmpty(prefix) ? prefix : StorageKeyValidator.Validate(prefix);

    /// <summary>Throws when a listing holds more than <paramref name="maxKeys"/> keys.</summary>
    public static void EnsureListable(int count, int maxKeys)
    {
        if (count > maxKeys)
        {
            throw new InvalidOperationException($"The listing holds more than {maxKeys} keys; list a narrower prefix.");
        }
    }

    /// <summary>Throws when an object of <paramref name="sizeBytes"/> is over <paramref name="maxBytes"/>.</summary>
    public static void EnsureReadable(string key, long sizeBytes, long maxBytes)
    {
        if (sizeBytes > maxBytes)
        {
            throw new InvalidOperationException(
                $"Object '{key}' is over the limit of {maxBytes} bytes for reading it into memory; open it as a stream instead.");
        }
    }

    /// <summary>An in-memory destination that refuses to grow past <paramref name="maxBytes"/>.</summary>
    public static MemoryStream CreateBuffer(string key, long maxBytes) => new BoundedBuffer(key, maxBytes);

    /// <summary>Reads <paramref name="source"/> to its end, failing as soon as it is over <paramref name="maxBytes"/>.</summary>
    public static async Task<byte[]> ReadToEndAsync(Stream source, string key, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var buffer = CreateBuffer(key, maxBytes);
        await source.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private sealed class BoundedBuffer(string key, long maxBytes) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureReadable(key, Position + count, maxBytes);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureReadable(key, Position + buffer.Length, maxBytes);
            base.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            EnsureReadable(key, Position + count, maxBytes);
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            EnsureReadable(key, Position + buffer.Length, maxBytes);
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override void WriteByte(byte value)
        {
            EnsureReadable(key, Position + 1, maxBytes);
            base.WriteByte(value);
        }
    }
}
