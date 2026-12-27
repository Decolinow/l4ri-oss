using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;

namespace Lari.AI.Documents;

/// <summary>
/// Parser for a <c>.png</c> or <c>.jpg</c> file: no text of its own, and the image as the one attachment, so OCR reads it when it is
/// available for the tenant. A file whose bytes are not PNG or JPEG is refused.
/// </summary>
public class ImageParser : IDocumentParser
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47];
    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];

    /// <inheritdoc/>
    public bool CanParse(string extension)
        => extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg";

    /// <inheritdoc/>
    public async Task<DocumentContent> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        var contentType = bytes.AsSpan().StartsWith(PngSignature) ? "image/png"
            : bytes.AsSpan().StartsWith(JpegSignature) ? "image/jpeg"
            : throw new InvalidDataException($"The file is not a valid '{Path.GetExtension(fileName).ToLowerInvariant()}' image.");

        return new DocumentContent(string.Empty, [new DocumentAttachment(Path.GetFileName(fileName), contentType, Convert.ToBase64String(bytes))]);
    }
}
