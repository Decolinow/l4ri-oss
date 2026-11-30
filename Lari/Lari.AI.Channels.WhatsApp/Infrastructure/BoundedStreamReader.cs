namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Reads a request or response body into memory without ever buffering more
/// than a configured maximum. The reader stops one byte past the limit, so an
/// oversized or endless body is never drained into memory.
/// </summary>
public static class BoundedStreamReader
{
    private const int ChunkSize = 8192;

    /// <summary>
    /// Returns the full body when it is no longer than <paramref name="maxBytes"/>;
    /// returns <c>null</c> as soon as the body is known to exceed it.
    /// </summary>
    public static async Task<byte[]?> ReadUpToAsync(
        Stream stream,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        var buffer = new MemoryStream();
        var chunk = new byte[ChunkSize];

        while (true)
        {
            // Reading one byte past the limit is how an overflow is detected.
            var allowance = maxBytes + 1 - buffer.Length;
            if (allowance <= 0)
            {
                return null;
            }

            var read = await stream.ReadAsync(
                chunk.AsMemory(0, (int)Math.Min(chunk.Length, allowance)),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            buffer.Write(chunk, 0, read);
        }
    }
}
