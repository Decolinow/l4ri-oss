using System.Text;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>Strict UTF-8 text decoding: invalid sequences and NUL characters mean the bytes are not text.</summary>
public static class CliTextDecoder
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Decodes the bytes as strict UTF-8. Returns <c>false</c> when they are not valid UTF-8 text.
    /// </summary>
    public static bool TryDecode(byte[] bytes, out string text)
    {
        text = string.Empty;
        var span = bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) span = span[3..];
        try { text = Strict.GetString(span); }
        catch (DecoderFallbackException) { return false; }
        return !text.Contains('\0');
    }
}
