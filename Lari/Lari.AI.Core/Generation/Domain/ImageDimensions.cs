namespace Lari.AI.Core.Generation.Domain;

/// <summary>
/// Reads the pixel size of an image from its header, without decoding it and without a dependency: PNG, JPEG, GIF and WebP (lossy, lossless
/// and extended). Anything else, a truncated file or a zero size is <c>null</c>: the size is then unknown, never guessed. It never throws.
/// </summary>
public static class ImageDimensions
{
    /// <summary>The (width, height) of the image, or <c>null</c> when the bytes are not a supported image or the header is incomplete.</summary>
    public static (int Width, int Height)? TryRead(ReadOnlySpan<byte> data)
    {
        try
        {
            var size = Png(data) ?? Jpeg(data) ?? Gif(data) ?? WebP(data);
            return size is { Width: > 0, Height: > 0 } ? size : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static (int Width, int Height)? Png(ReadOnlySpan<byte> d)
    {
        // 8-byte signature, then the IHDR chunk: length(4) "IHDR" width(4) height(4), big endian.
        if (d.Length < 24 || d[0] != 0x89 || d[1] != 0x50 || d[2] != 0x4E || d[3] != 0x47 || d[4] != 0x0D || d[5] != 0x0A || d[6] != 0x1A || d[7] != 0x0A) return null;
        if (d[12] != (byte)'I' || d[13] != (byte)'H' || d[14] != (byte)'D' || d[15] != (byte)'R') return null;
        return (BigEndian32(d, 16), BigEndian32(d, 20));
    }

    private static (int Width, int Height)? Gif(ReadOnlySpan<byte> d)
    {
        if (d.Length < 10 || d[0] != (byte)'G' || d[1] != (byte)'I' || d[2] != (byte)'F' || d[3] != (byte)'8') return null;
        return (d[6] | d[7] << 8, d[8] | d[9] << 8);
    }

    private static (int Width, int Height)? Jpeg(ReadOnlySpan<byte> d)
    {
        if (d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8) return null;
        var i = 2;
        while (i + 3 < d.Length)
        {
            if (d[i] != 0xFF)
            {
                i++;
                continue;
            }

            var marker = d[i + 1];
            if (marker == 0xFF)
            {
                i++;
                continue;
            }

            // Markers with no length: TEM, RSTn, SOI, EOI.
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD9)
            {
                i += 2;
                continue;
            }

            var length = d[i + 2] << 8 | d[i + 3];
            // The start-of-frame markers carry the size: SOF0-SOF15 except DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                if (i + 8 >= d.Length) return null;
                return (d[i + 7] << 8 | d[i + 8], d[i + 5] << 8 | d[i + 6]);
            }

            if (length < 2) return null;
            i += 2 + length;
        }

        return null;
    }

    private static (int Width, int Height)? WebP(ReadOnlySpan<byte> d)
    {
        if (d.Length < 21 || d[0] != (byte)'R' || d[1] != (byte)'I' || d[2] != (byte)'F' || d[3] != (byte)'F'
            || d[8] != (byte)'W' || d[9] != (byte)'E' || d[10] != (byte)'B' || d[11] != (byte)'P') return null;
        if (d[12] == (byte)'V' && d[13] == (byte)'P' && d[14] == (byte)'8')
        {
            switch (d[15])
            {
                case (byte)' ':
                    // Lossy: frame tag (3 bytes), start code 9D 01 2A, then 14-bit width and height, little endian.
                    if (d.Length < 30 || d[23] != 0x9D || d[24] != 0x01 || d[25] != 0x2A) return null;
                    return ((d[26] | d[27] << 8) & 0x3FFF, (d[28] | d[29] << 8) & 0x3FFF);
                case (byte)'L':
                    // Lossless: signature 0x2F, then 14-bit (width - 1) and 14-bit (height - 1).
                    if (d.Length < 25 || d[20] != 0x2F) return null;
                    var bits = (uint)d[21] | (uint)d[22] << 8 | (uint)d[23] << 16 | (uint)d[24] << 24;
                    return ((int)(bits & 0x3FFF) + 1, (int)(bits >> 14 & 0x3FFF) + 1);
                case (byte)'X':
                    // Extended: canvas width - 1 and height - 1 as 24-bit little endian.
                    if (d.Length < 30) return null;
                    return ((d[24] | d[25] << 8 | d[26] << 16) + 1, (d[27] | d[28] << 8 | d[29] << 16) + 1);
            }
        }

        return null;
    }

    private static int BigEndian32(ReadOnlySpan<byte> d, int offset)
    {
        var value = (uint)d[offset] << 24 | (uint)d[offset + 1] << 16 | (uint)d[offset + 2] << 8 | d[offset + 3];
        return value > int.MaxValue ? 0 : (int)value;
    }
}
