using System.Buffers.Binary;

namespace Lari.AI.Storage.Images;

/// <summary>The image formats the chat accepts.</summary>
public enum UserImageFormat
{
    /// <summary>PNG, not animated.</summary>
    Png,

    /// <summary>JPEG (baseline or progressive).</summary>
    Jpeg,

    /// <summary>WebP, lossy or lossless, not animated.</summary>
    WebP,
}

/// <summary>What the inspector learned about an image from its headers.</summary>
/// <param name="Format">The format, decided by the first bytes.</param>
/// <param name="Width">Pixel width declared by the headers.</param>
/// <param name="Height">Pixel height declared by the headers.</param>
public sealed record UserImageInfo(UserImageFormat Format, int Width, int Height)
{
    /// <summary>The media type of the format.</summary>
    public string ContentType => ContentTypeOf(Format);

    /// <summary>The media type of <paramref name="format"/>.</summary>
    public static string ContentTypeOf(UserImageFormat format) => format switch
    {
        UserImageFormat.Png => "image/png",
        UserImageFormat.Jpeg => "image/jpeg",
        _ => "image/webp",
    };
}

/// <summary>
/// Decides what an uploaded file is from its bytes only, and refuses what the chat does not take, without decoding any pixel:
/// the type from the signature (never the file name or the client content type), the declared size, a malformed structure,
/// bytes after the end of the image, animation, and dimensions outside the allowed range. The width and height come from the
/// headers, so an image that declares a huge size is refused before a decoder allocates anything for it.
/// </summary>
public static class UserImageInspector
{
    /// <summary>The shorter side must be at least this many pixels.</summary>
    public const int MinShortSide = 256;

    /// <summary>The longer side must be at most this many pixels.</summary>
    public const int MaxLongSide = 4096;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Inspects <paramref name="data"/> and returns its format and size, or throws <see cref="UserImageRejectedException"/>.</summary>
    /// <param name="data">The whole file as received.</param>
    public static UserImageInfo Inspect(ReadOnlySpan<byte> data)
    {
        var info = Sniff(data) switch
        {
            UserImageFormat.Png => InspectPng(data),
            UserImageFormat.Jpeg => InspectJpeg(data),
            _ => InspectWebP(data),
        };
        if (info.Width <= 0 || info.Height <= 0)
        {
            throw Malformed("The image has no size.");
        }

        if (Math.Min(info.Width, info.Height) < MinShortSide || Math.Max(info.Width, info.Height) > MaxLongSide)
        {
            throw new UserImageRejectedException(
                UserImageRejectedException.Dimensions,
                $"The image is {info.Width}x{info.Height} px. The shorter side must be at least {MinShortSide} px and the longer side at most {MaxLongSide} px.");
        }

        return info;
    }

    /// <summary>The format named by the first bytes, or <see cref="UserImageRejectedException"/> (<c>image_type_not_supported</c>).</summary>
    public static UserImageFormat Sniff(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 && data[..8].SequenceEqual(PngSignature))
        {
            return UserImageFormat.Png;
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return UserImageFormat.Jpeg;
        }

        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return UserImageFormat.WebP;
        }

        throw new UserImageRejectedException(
            UserImageRejectedException.TypeNotSupported,
            "The file is not a PNG, JPEG or WebP image.");
    }

    private static UserImageInfo InspectPng(ReadOnlySpan<byte> data)
    {
        var position = PngSignature.Length;
        var sawHeader = false;
        var sawData = false;
        int width = 0, height = 0;
        while (true)
        {
            if (data.Length - position < 12)
            {
                throw Malformed("The PNG ends before its end chunk.");
            }

            var length = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            var type = data.Slice(position + 4, 4);
            if (length > (uint)(data.Length - position - 12))
            {
                throw Malformed("A PNG chunk is longer than the file.");
            }

            var body = data.Slice(position + 8, (int)length);
            if (!sawHeader)
            {
                if (!type.SequenceEqual("IHDR"u8) || length != 13)
                {
                    throw Malformed("The PNG does not start with a header chunk.");
                }

                var declaredWidth = BinaryPrimitives.ReadUInt32BigEndian(body);
                var declaredHeight = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                width = declaredWidth > int.MaxValue ? int.MaxValue : (int)declaredWidth;
                height = declaredHeight > int.MaxValue ? int.MaxValue : (int)declaredHeight;
                sawHeader = true;
            }
            else if (type.SequenceEqual("acTL"u8))
            {
                throw Animated();
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                sawData = true;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (!sawData)
                {
                    throw Malformed("The PNG has no image data.");
                }

                if (position + 12 != data.Length)
                {
                    throw Trailing();
                }

                return new UserImageInfo(UserImageFormat.Png, width, height);
            }

            position += 12 + (int)length;
        }
    }

    private static UserImageInfo InspectJpeg(ReadOnlySpan<byte> data)
    {
        var position = 2;
        int width = 0, height = 0;
        var sawFrame = false;
        var sawScan = false;
        while (true)
        {
            // A marker is 0xFF and a code; any number of 0xFF fill bytes may come before the code.
            if (position >= data.Length || data[position] != 0xFF)
            {
                throw Malformed("The JPEG has a broken segment structure.");
            }

            while (position < data.Length && data[position] == 0xFF)
            {
                position++;
            }

            if (position >= data.Length)
            {
                throw Malformed("The JPEG ends inside a marker.");
            }

            var marker = data[position++];
            if (marker == 0xD9)
            {
                if (!sawFrame || !sawScan)
                {
                    throw Malformed("The JPEG has no image data.");
                }

                if (position != data.Length)
                {
                    throw Trailing();
                }

                return new UserImageInfo(UserImageFormat.Jpeg, width, height);
            }

            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                if (marker == 0xD8 || marker == 0x00)
                {
                    throw Malformed("The JPEG has a stray marker.");
                }

                continue;
            }

            if (data.Length - position < 2)
            {
                throw Malformed("The JPEG ends inside a segment.");
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data[position..]);
            if (length < 2 || length > data.Length - position)
            {
                throw Malformed("A JPEG segment is longer than the file.");
            }

            var isFrame = marker is >= 0xC0 and <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isFrame)
            {
                if (length < 8)
                {
                    throw Malformed("The JPEG frame header is too short.");
                }

                if (sawFrame)
                {
                    throw Malformed("The JPEG has more than one frame.");
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(data[(position + 3)..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(data[(position + 5)..]);
                sawFrame = true;
            }

            position += length;
            if (marker == 0xDA)
            {
                if (!sawFrame)
                {
                    throw Malformed("The JPEG has a scan before its frame header.");
                }

                sawScan = true;
                // The entropy-coded data follows: 0xFF 0x00 is a data byte, 0xFF 0xD0-0xD7 a restart marker, 0xFF 0xFF a fill.
                while (position < data.Length - 1)
                {
                    if (data[position] == 0xFF && data[position + 1] != 0x00 && data[position + 1] != 0xFF
                        && !(data[position + 1] >= 0xD0 && data[position + 1] <= 0xD7))
                    {
                        break;
                    }

                    position++;
                }

                if (position >= data.Length - 1)
                {
                    throw Malformed("The JPEG ends before its end marker.");
                }
            }
        }
    }

    private static UserImageInfo InspectWebP(ReadOnlySpan<byte> data)
    {
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var expected = (long)riffSize + 8;
        if (expected > data.Length)
        {
            throw Malformed("The WebP is shorter than its header says.");
        }

        if (expected < data.Length)
        {
            throw Trailing();
        }

        var position = 12;
        int width = 0, height = 0;
        var sawImage = false;
        var sawExtended = false;
        while (position < data.Length)
        {
            if (data.Length - position < 8)
            {
                throw Malformed("The WebP ends inside a chunk header.");
            }

            var type = data.Slice(position, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 4)..]);
            var padded = (long)length + (length & 1);
            if (padded > data.Length - position - 8)
            {
                throw Malformed("A WebP chunk is longer than the file.");
            }

            var body = data.Slice(position + 8, (int)length);
            if (type.SequenceEqual("ANIM"u8) || type.SequenceEqual("ANMF"u8))
            {
                throw Animated();
            }

            if (type.SequenceEqual("VP8X"u8))
            {
                if (length < 10 || position != 12)
                {
                    throw Malformed("The WebP extended header is not the first chunk or is too short.");
                }

                if ((body[0] & 0x02) != 0)
                {
                    throw Animated();
                }

                sawExtended = true;
                width = 1 + (body[4] | (body[5] << 8) | (body[6] << 16));
                height = 1 + (body[7] | (body[8] << 8) | (body[9] << 16));
            }
            else if (type.SequenceEqual("VP8 "u8))
            {
                if (length < 10 || body[3] != 0x9D || body[4] != 0x01 || body[5] != 0x2A)
                {
                    throw Malformed("The WebP lossy frame header is not valid.");
                }

                sawImage = true;
                if (!sawExtended)
                {
                    width = BinaryPrimitives.ReadUInt16LittleEndian(body[6..]) & 0x3FFF;
                    height = BinaryPrimitives.ReadUInt16LittleEndian(body[8..]) & 0x3FFF;
                }
            }
            else if (type.SequenceEqual("VP8L"u8))
            {
                if (length < 5 || body[0] != 0x2F)
                {
                    throw Malformed("The WebP lossless header is not valid.");
                }

                sawImage = true;
                if (!sawExtended)
                {
                    var bits = BinaryPrimitives.ReadUInt32LittleEndian(body[1..]);
                    width = (int)(bits & 0x3FFF) + 1;
                    height = (int)((bits >> 14) & 0x3FFF) + 1;
                }
            }

            position += 8 + (int)padded;
        }

        if (!sawImage)
        {
            throw Malformed("The WebP has no image data.");
        }

        return new UserImageInfo(UserImageFormat.WebP, width, height);
    }

    private static UserImageRejectedException Malformed(string message)
        => new(UserImageRejectedException.Malformed, message);

    private static UserImageRejectedException Trailing()
        => new(UserImageRejectedException.TrailingData, "The file has extra data after the end of the image. Save the picture again as a plain PNG, JPEG or WebP.");

    private static UserImageRejectedException Animated()
        => new(UserImageRejectedException.Animated, "Animated images are not supported. Attach a still image.");
}
