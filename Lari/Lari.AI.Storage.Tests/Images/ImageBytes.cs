using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Lari.AI.Storage.Tests.Images;

/// <summary>Builds the smallest files whose headers and structure are those of a PNG, JPEG or WebP: the inspector reads no pixels.</summary>
internal static class ImageBytes
{
    public static byte[] Png(int width, int height, Action<List<byte>>? beforeEnd = null, bool animated = false, byte[]? trailing = null)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = 8;
        header[9] = 2;
        PngChunk(bytes, "IHDR", header);
        if (animated)
        {
            PngChunk(bytes, "acTL", new byte[8]);
        }

        PngChunk(bytes, "IDAT", Zlib([0, 0, 0, 0]));
        beforeEnd?.Invoke(bytes);
        PngChunk(bytes, "IEND", []);
        if (trailing is not null)
        {
            bytes.AddRange(trailing);
        }

        return bytes.ToArray();
    }

    public static void PngChunk(List<byte> bytes, string type, byte[] body)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)body.Length);
        bytes.AddRange(length);
        bytes.AddRange(Encoding.ASCII.GetBytes(type));
        bytes.AddRange(body);
        bytes.AddRange(new byte[4]); // the inspector does not check the CRC, the decoder does
    }

    private static byte[] Zlib(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        return output.ToArray();
    }

    /// <summary>SOI, an EXIF segment that itself contains an end-of-image marker, the frame header, a scan with data, EOI.</summary>
    public static byte[] Jpeg(int width, int height, byte[]? trailing = null, bool withExifThumbnailMarker = true, bool missingEoi = false)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        if (withExifThumbnailMarker)
        {
            // An APP1 that contains FF D9 inside its payload (an embedded thumbnail): it must be skipped by length.
            bytes.AddRange(new byte[] { 0xFF, 0xE1, 0x00, 0x08, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0xFF, 0xD9 });
        }

        bytes.AddRange(new byte[] { 0xFF, 0xC0, 0x00, 0x11, 0x08 });
        bytes.Add((byte)(height >> 8));
        bytes.Add((byte)height);
        bytes.Add((byte)(width >> 8));
        bytes.Add((byte)width);
        bytes.AddRange(new byte[] { 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01 });
        bytes.AddRange(new byte[] { 0xFF, 0xDA, 0x00, 0x0C, 0x03, 0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3F, 0x00 });
        // Entropy-coded data: a stuffed 0xFF 0x00, a restart marker and plain bytes.
        bytes.AddRange(new byte[] { 0x12, 0x34, 0xFF, 0x00, 0x56, 0xFF, 0xD0, 0x78, 0x9A });
        if (!missingEoi)
        {
            bytes.AddRange(new byte[] { 0xFF, 0xD9 });
        }

        if (trailing is not null)
        {
            bytes.AddRange(trailing);
        }

        return bytes.ToArray();
    }

    /// <summary>A lossy (<c>VP8 </c>) WebP, or a lossless (<c>VP8L</c>) one, optionally with the extended header and animation.</summary>
    public static byte[] WebP(int width, int height, bool lossless = false, bool extended = false, bool animationFlag = false, bool animChunk = false, byte[]? trailing = null, int riffSizeDelta = 0)
    {
        var chunks = new List<byte>();
        if (extended)
        {
            var body = new byte[10];
            body[0] = animationFlag ? (byte)0x02 : (byte)0;
            Write24(body, 4, width - 1);
            Write24(body, 7, height - 1);
            Chunk(chunks, "VP8X", body);
        }

        if (animChunk)
        {
            Chunk(chunks, "ANIM", new byte[6]);
        }

        if (lossless)
        {
            var body = new byte[10];
            body[0] = 0x2F;
            var bits = (uint)(width - 1) | ((uint)(height - 1) << 14);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(1), bits);
            Chunk(chunks, "VP8L", body);
        }
        else
        {
            var body = new byte[11]; // odd length, so the chunk is padded
            body[3] = 0x9D;
            body[4] = 0x01;
            body[5] = 0x2A;
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), (ushort)height);
            Chunk(chunks, "VP8 ", body);
        }

        var file = new List<byte>();
        file.AddRange(Encoding.ASCII.GetBytes("RIFF"));
        var size = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)(chunks.Count + 4 + riffSizeDelta));
        file.AddRange(size);
        file.AddRange(Encoding.ASCII.GetBytes("WEBP"));
        file.AddRange(chunks);
        if (trailing is not null)
        {
            file.AddRange(trailing);
        }

        return file.ToArray();
    }

    private static void Chunk(List<byte> chunks, string type, byte[] body)
    {
        chunks.AddRange(Encoding.ASCII.GetBytes(type));
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)body.Length);
        chunks.AddRange(length);
        chunks.AddRange(body);
        if (body.Length % 2 == 1)
        {
            chunks.Add(0);
        }
    }

    private static void Write24(byte[] target, int offset, int value)
    {
        target[offset] = (byte)value;
        target[offset + 1] = (byte)(value >> 8);
        target[offset + 2] = (byte)(value >> 16);
    }
}
