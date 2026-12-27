using Lari.AI.Providers.ComfyUi.Exceptions;

namespace Lari.AI.Providers.ComfyUi.Http;

/// <summary>A file the history of a job lists as an output. Never used before <see cref="Validate"/> passes.</summary>
internal sealed record ComfyUiOutputFile(string Filename, string Subfolder, string Type)
{
    public const string OutputType = "output";
    private const int MaxLength = 255;

    /// <summary>Refuses a reference that could reach outside the output folder or a file that is not an output.</summary>
    public void Validate()
    {
        if (!string.Equals(Type, OutputType, StringComparison.Ordinal))
        {
            throw Refused("only files of type 'output' are downloaded");
        }

        if (string.IsNullOrWhiteSpace(Filename) || Filename.Length > MaxLength || Filename is "." or ".."
            || Filename.Contains("..", StringComparison.Ordinal)
            || Filename.AsSpan().IndexOfAny('/', '\\', ':') >= 0
            || Filename.Any(char.IsControl))
        {
            throw Refused("the file name is not a plain file name");
        }

        if (Subfolder.Length > 0
            && (Subfolder.Length > MaxLength || Subfolder.StartsWith('/') || Subfolder.Contains('\\') || Subfolder.Contains(':')
                || Subfolder.Any(char.IsControl)
                || Subfolder.Split('/').Any(segment => segment.Length == 0 || segment is "." or "..")))
        {
            throw Refused("the subfolder is not a relative path");
        }
    }

    private static ComfyUiException Refused(string reason)
        => new($"ComfyUI listed an output file that is refused: {reason}.", ComfyUiErrorCategory.InvalidOutput);
}

/// <summary>A downloaded image; the media type comes from the file signature, not from a response header.</summary>
internal sealed record ComfyUiDownloadedImage(byte[] Content, string ContentType);

/// <summary>
/// Downloads an output image from <c>GET /view</c>. The URL is built here from the configured BaseUrl, the validated
/// file name and subfolder and the fixed type <c>output</c>; no URL from a response is ever followed, and a redirect is
/// refused. The body is read with a byte cap while streaming and must have the signature of a PNG, JPEG or WebP image.
/// </summary>
internal sealed class ComfyUiImageDownloader(ComfyUiRequestSender sender, long maxBytes, TimeSpan timeout)
{
    public async Task<ComfyUiDownloadedImage> DownloadAsync(ComfyUiOutputFile file, CancellationToken cancellationToken)
    {
        file.Validate();
        var query = $"filename={Uri.EscapeDataString(file.Filename)}&subfolder={Uri.EscapeDataString(file.Subfolder)}"
            + $"&type={ComfyUiOutputFile.OutputType}";
        return await sender.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, sender.Url("view", query)),
            ReadImageAsync,
            isRead: true,
            timeout,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Downloads an output video; the body must have the signature of an MP4 or WebM file.</summary>
    public async Task<ComfyUiDownloadedImage> DownloadVideoAsync(ComfyUiOutputFile file, CancellationToken cancellationToken)
    {
        file.Validate();
        var query = $"filename={Uri.EscapeDataString(file.Filename)}&subfolder={Uri.EscapeDataString(file.Subfolder)}"
            + $"&type={ComfyUiOutputFile.OutputType}";
        return await sender.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, sender.Url("view", query)),
            async (response, token) =>
            {
                var bytes = await ReadBytesAsync(response, token).ConfigureAwait(false);
                var contentType = DetectVideoContentType(bytes)
                    ?? throw new ComfyUiException("ComfyUI returned a file that is not an MP4 or WebM video.", ComfyUiErrorCategory.InvalidOutput);
                return new ComfyUiDownloadedImage(bytes, contentType);
            },
            isRead: true,
            timeout,
            cancellationToken).ConfigureAwait(false);
    }

    internal static string? DetectVideoContentType(byte[] b)
    {
        if (b.Length < 12)
        {
            return null;
        }

        if (b.AsSpan(4, 4).SequenceEqual("ftyp"u8))
        {
            return "video/mp4";
        }

        return b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3 ? "video/webm" : null;
    }

    private async Task<ComfyUiDownloadedImage> ReadImageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var bytes = await ReadBytesAsync(response, cancellationToken).ConfigureAwait(false);
        var contentType = DetectContentType(bytes)
            ?? throw new ComfyUiException("ComfyUI returned a file that is not a PNG, JPEG or WebP image.", ComfyUiErrorCategory.InvalidOutput);
        return new ComfyUiDownloadedImage(bytes, contentType);
    }

    private async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            throw TooLarge();
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            // Undeclared lengths (chunked transfer) are enforced on the streamed byte count.
            if (buffer.Length + read > maxBytes)
            {
                throw TooLarge();
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private ComfyUiException TooLarge()
        => new($"The ComfyUI output exceeds the maximum download size of {maxBytes} bytes.", ComfyUiErrorCategory.InvalidOutput);

    internal static string? DetectContentType(byte[] b)
    {
        if (b.Length < 12)
        {
            return null;
        }

        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
        {
            return "image/png";
        }

        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
        {
            return "image/jpeg";
        }

        return b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F'
            && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P'
                ? "image/webp"
                : null;
    }
}
