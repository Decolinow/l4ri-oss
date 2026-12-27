namespace Lari.AI.Storage.Images;

/// <summary>
/// Re-encodes an image the inspector already accepted, so the stored copy carries no metadata (EXIF, GPS, XMP, text chunks) and
/// nothing the original appended. The adapter lives in its own package (<c>Lari.AI.Imaging.Magick</c>) because it needs a native
/// imaging library; a host without one keeps image upload off.
/// </summary>
public interface IUserImageSanitizer
{
    /// <summary>
    /// Decodes <paramref name="source"/> as <paramref name="format"/> only (never a format detected from a name), turns it upright by
    /// its orientation tag, and writes it again in the same format without metadata.
    /// Throws <see cref="UserImageRejectedException"/> (<c>image_malformed</c>) when the pixels cannot be decoded.
    /// </summary>
    /// <param name="source">The bytes the inspector accepted.</param>
    /// <param name="format">The format the inspector found.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    Task<SanitizedImage> SanitizeAsync(ReadOnlyMemory<byte> source, UserImageFormat format, CancellationToken cancellationToken = default);
}

/// <summary>An image after re-encoding.</summary>
/// <param name="Content">The new bytes.</param>
/// <param name="ContentType">The media type of <paramref name="Content"/>.</param>
/// <param name="Width">Pixel width after the orientation was applied.</param>
/// <param name="Height">Pixel height after the orientation was applied.</param>
public sealed record SanitizedImage(byte[] Content, string ContentType, int Width, int Height);
