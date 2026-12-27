namespace Lari.AI.Providers.ComfyUi.Http;

/// <summary>
/// Removes the text chunks (<c>tEXt</c>, <c>zTXt</c>, <c>iTXt</c>) of a PNG image. ComfyUI writes the prompt and the whole
/// workflow there, so an image that leaves the provider with them would carry the prompt text, node graph and file names.
/// All other chunks, and the pixel data, are copied unchanged. A byte array that is not a well-formed PNG is returned as is.
/// </summary>
internal static class ComfyUiPngMetadata
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static byte[] StripTextChunks(byte[] png)
    {
        if (png.Length < Signature.Length + 12 || !png.AsSpan(0, Signature.Length).SequenceEqual(Signature))
        {
            return png;
        }

        using var output = new MemoryStream(png.Length);
        output.Write(png, 0, Signature.Length);
        var position = Signature.Length;
        var removed = false;
        while (position + 12 <= png.Length)
        {
            var length = (uint)((png[position] << 24) | (png[position + 1] << 16) | (png[position + 2] << 8) | png[position + 3]);
            var chunkSize = 12L + length;
            if (position + chunkSize > png.Length)
            {
                return png;
            }

            var type = System.Text.Encoding.ASCII.GetString(png, position + 4, 4);
            if (type is "tEXt" or "zTXt" or "iTXt")
            {
                removed = true;
            }
            else
            {
                output.Write(png, position, (int)chunkSize);
            }

            position += (int)chunkSize;
            if (type == "IEND")
            {
                break;
            }
        }

        return removed ? output.ToArray() : png;
    }
}
