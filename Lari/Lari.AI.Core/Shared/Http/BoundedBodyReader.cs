namespace Lari.AI.Core.Shared.Http;

/// <summary>Reads a response body without ever holding more than a given number of bytes.</summary>
public static class BoundedBodyReader
{
    /// <summary>
    /// Reads the whole body. Returns <c>null</c> as soon as the body is known to be larger than <paramref name="maxBytes"/>:
    /// from the declared <c>Content-Length</c> when there is one, otherwise from the bytes streamed so far, so a chunked
    /// answer cannot grow without a bound.
    /// </summary>
    /// <param name="content">The response content.</param>
    /// <param name="maxBytes">The largest accepted body, in bytes.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The body, or <c>null</c> when it exceeds the limit.</returns>
    public static async Task<byte[]?> TryReadAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
