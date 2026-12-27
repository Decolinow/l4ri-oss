using System.Text;

namespace Lari.AI.Documents;

/// <summary>
/// Decodes the bytes of a text file. A byte order mark decides first; without one the bytes are read as strict UTF-8, and
/// bytes that are not valid UTF-8 are read as Windows-1252 (the encoding of the spreadsheet exports that make up most
/// non-UTF-8 text in Portuguese and Spanish), so accented letters are not replaced by U+FFFD.
/// </summary>
internal static class TextDecoding
{
    /// <summary>The <c>metadata["encoding"]</c> value of text read as UTF-8.</summary>
    public const string Utf8 = "utf-8";

    /// <summary>The <c>metadata["encoding"]</c> value of text that was not valid UTF-8.</summary>
    public const string Windows1252 = "windows-1252";

    /// <summary>Reads the stream to the end (it stays open) and decodes it.</summary>
    public static async Task<(string Text, string Encoding)> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        if (IsBinary(bytes))
        {
            throw new InvalidDataException(
                "The file is not a text file: its content is binary (a PDF, an image, an archive or an Office document under the wrong extension).");
        }

        return Decode(bytes);
    }

    // A renamed binary file would otherwise be decoded as Windows-1252 and indexed as noise. A UTF-16 or UTF-32 byte order
    // mark explains zero bytes; without one a known file signature or a zero byte near the start means this is not text.
    private static bool IsBinary(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) || bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xFE, 0xFF]))
        {
            return false;
        }

        return bytes.StartsWith("%PDF-"u8)
            || bytes.StartsWith("PK\u0003\u0004"u8)
            || bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0])
            || bytes[..Math.Min(bytes.Length, 8192)].Contains((byte)0);
    }

    /// <summary>Decodes the bytes and names the encoding that was used.</summary>
    public static (string Text, string Encoding) Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (Encoding.UTF8.GetString(bytes[3..]), Utf8);
        }

        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0)
        {
            return (Encoding.UTF32.GetString(bytes[4..]), "utf-32");
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode.GetString(bytes[2..]), "utf-16");
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode.GetString(bytes[2..]), "utf-16be");
        }

        try
        {
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes), Utf8);
        }
        catch (DecoderFallbackException)
        {
            return (Legacy().GetString(bytes), Windows1252);
        }
    }

    private static Encoding Legacy()
    {
        try
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(1252) ?? Encoding.Latin1;
        }
        catch (ArgumentException)
        {
            return Encoding.Latin1;
        }
    }
}
