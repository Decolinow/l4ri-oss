using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Providers.Pollinations.Media;

/// <summary>Size and signature checks for the files Pollinations returns: the body, the header and the URL are never trusted alone.</summary>
internal static class PollinationsMediaGuards
{
    /// <summary>Reads the body without holding more than <paramref name="maxBytes"/>; a larger body throws <see cref="InvalidDataException"/>.</summary>
    public static async Task<byte[]> ReadBoundedAsync(
        HttpContent content, long maxBytes, string what, CancellationToken cancellationToken)
        => await BoundedBodyReader.TryReadAsync(content, maxBytes, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException($"The Pollinations {what} is larger than the limit of {maxBytes} bytes.");

    /// <summary>The image type named by the signature of <paramref name="bytes"/>, or null when it is not a PNG, JPEG, WebP or GIF image.</summary>
    public static string? SniffImageType(byte[] bytes)
    {
        if (bytes.Length < 12)
        {
            return null;
        }

        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return "image/png";
        }

        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return "image/webp";
        }

        return bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' ? "image/gif" : null;
    }

    /// <summary>True when <paramref name="bytes"/> starts with an MP4 <c>ftyp</c> box.</summary>
    public static bool HasMp4Signature(byte[] bytes)
        => bytes.Length >= 12 && bytes[4] == (byte)'f' && bytes[5] == (byte)'t' && bytes[6] == (byte)'y' && bytes[7] == (byte)'p';
}
