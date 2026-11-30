using System.Buffers.Binary;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ComfyUi.Configuration;

namespace Lari.AI.Providers.ComfyUi.Media;

internal static class ComfyUiReferenceImage
{
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static ReadOnlySpan<byte> JpegSignature => [255, 216, 255];

    public static string Validate(ReferenceAsset reference, ComfyUiHostPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(policy);

        if (!reference.IsMaterialized)
        {
            throw new ArgumentException("ComfyUI img2img requires a materialized reference image.", nameof(reference));
        }

        var content = reference.Content!;
        if (content.LongLength > policy.MaxReferenceBytes)
        {
            throw new ArgumentException(
                $"The reference image is larger than the host limit of {policy.MaxReferenceBytes} bytes.",
                nameof(reference));
        }

        var contentType = reference.ContentType?.Split(';', 2)[0].Trim();
        var (extension, dimensions) = contentType switch
        {
            "image/png" when content.AsSpan().StartsWith(PngSignature) => (".png", ReadPngDimensions(content)),
            "image/jpeg" when content.AsSpan().StartsWith(JpegSignature) => (".jpg", ReadJpegDimensions(content)),
            "image/webp" when IsWebp(content) => (".webp", ReadWebpDimensions(content)),
            _ => throw new ArgumentException("Reference content type and image signature must match PNG, JPEG or WebP.", nameof(reference))
        };

        var (width, height) = dimensions;
        if (width <= 0 || height <= 0
            || width > ComfyUiHostPolicy.MaxSideCeiling
            || height > ComfyUiHostPolicy.MaxSideCeiling
            || (long)width * height > policy.MaxReferencePixels)
        {
            throw new ArgumentException("The reference image dimensions exceed the host limit.", nameof(reference));
        }

        return extension;
    }

    private static (int Width, int Height) ReadPngDimensions(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 24 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            throw InvalidImage();
        }

        var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        return ToDimensions(width, height);
    }

    private static (int Width, int Height) ReadJpegDimensions(ReadOnlySpan<byte> bytes)
    {
        var offset = 2;
        while (offset < bytes.Length)
        {
            if (bytes[offset++] != 0xff)
            {
                throw InvalidImage();
            }

            while (offset < bytes.Length && bytes[offset] == 0xff)
            {
                offset++;
            }

            if (offset >= bytes.Length)
            {
                break;
            }

            var marker = bytes[offset++];
            if (marker is 0xd8 or 0xd9 or 0x01 or >= 0xd0 and <= 0xd7)
            {
                continue;
            }

            if (marker == 0xda || offset + 2 > bytes.Length)
            {
                break;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset, 2));
            if (segmentLength < 2 || offset + segmentLength > bytes.Length)
            {
                throw InvalidImage();
            }

            if (marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 or 0xc5 or 0xc6 or 0xc7
                or 0xc9 or 0xca or 0xcb or 0xcd or 0xce or 0xcf)
            {
                if (segmentLength < 7)
                {
                    throw InvalidImage();
                }

                var height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 5, 2));
                return (width, height);
            }

            offset += segmentLength;
        }

        throw InvalidImage();
    }

    private static (int Width, int Height) ReadWebpDimensions(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 30)
        {
            throw InvalidImage();
        }

        var chunk = bytes.Slice(12, 4);
        if (chunk.SequenceEqual("VP8X"u8))
        {
            return (
                1 + ReadUInt24LittleEndian(bytes.Slice(24, 3)),
                1 + ReadUInt24LittleEndian(bytes.Slice(27, 3)));
        }

        if (chunk.SequenceEqual("VP8L"u8) && bytes[20] == 0x2f)
        {
            var b1 = bytes[21];
            var b2 = bytes[22];
            var b3 = bytes[23];
            var b4 = bytes[24];
            var width = 1 + b1 + ((b2 & 0x3f) << 8);
            var height = 1 + (b2 >> 6) + (b3 << 2) + ((b4 & 0x0f) << 10);
            return (width, height);
        }

        if (chunk.SequenceEqual("VP8 "u8) && bytes[23] == 0x9d && bytes[24] == 0x01 && bytes[25] == 0x2a)
        {
            var width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(26, 2)) & 0x3fff;
            var height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(28, 2)) & 0x3fff;
            return (width, height);
        }

        throw InvalidImage();
    }

    private static bool IsWebp(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 30
            && bytes.Slice(0, 4).SequenceEqual("RIFF"u8)
            && bytes.Slice(8, 4).SequenceEqual("WEBP"u8);

    private static int ReadUInt24LittleEndian(ReadOnlySpan<byte> bytes)
        => bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);

    private static (int Width, int Height) ToDimensions(uint width, uint height)
        => width > int.MaxValue || height > int.MaxValue
            ? throw InvalidImage()
            : ((int)width, (int)height);

    private static ArgumentException InvalidImage()
        => new("The reference image has an invalid or unsupported image header.", "reference");
}
