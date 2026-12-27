namespace Lari.AI.Core.Generation.Domain;

/// <summary>Names the type of an image file from its first bytes, so a result is never typed from a header or a request alone.</summary>
public static class ImageSignature
{
    /// <summary>The media type (<c>image/png</c>, <c>image/jpeg</c>, <c>image/webp</c> or <c>image/gif</c>) the signature of <paramref name="data"/> names, or <c>null</c> when it is none of them. It never throws.</summary>
    public static string? DetectContentType(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
        {
            return null;
        }

        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            return "image/png";
        }

        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
        {
            return "image/webp";
        }

        return data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'8' ? "image/gif" : null;
    }
}
