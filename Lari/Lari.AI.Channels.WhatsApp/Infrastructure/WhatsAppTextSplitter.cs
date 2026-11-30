namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Splits outbound text into WhatsApp-sized messages. Text messages support
/// up to 4,096 characters; responses are broken at paragraph/word boundaries
/// within the window so agents don't produce oversized single messages.
/// </summary>
public static class WhatsAppTextSplitter
{
    /// <summary>Splits text into parts of at most <paramref name="maxLength"/> characters, preferring the last newline, then the last space, then a hard cut; leading newlines and spaces of each following part are dropped.</summary>
    /// <param name="text">The text to split.</param>
    /// <param name="maxLength">Maximum characters per part (default 4000, below the 4096 limit).</param>
    /// <returns>No parts for null or empty text, one part when it fits, otherwise the ordered parts.</returns>
    public static IReadOnlyList<string> Split(string? text, int maxLength = 4000)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        if (text.Length <= maxLength)
        {
            return [text];
        }

        var parts = new List<string>();
        var remaining = text;

        while (remaining.Length > maxLength)
        {
            var splitAt = remaining.LastIndexOf(
                '\n',
                maxLength,
                maxLength);

            if (splitAt <= 0)
            {
                splitAt = remaining.LastIndexOf(
                    ' ',
                    maxLength,
                    maxLength);
            }

            if (splitAt <= 0)
            {
                splitAt = maxLength;
            }

            parts.Add(remaining[..splitAt]);
            remaining = remaining[splitAt..].TrimStart('\n', ' ');
        }

        if (remaining.Length > 0)
        {
            parts.Add(remaining);
        }

        return parts;
    }
}
