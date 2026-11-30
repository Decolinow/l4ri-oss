using Lari.AI.Core.Retrieval.Domain;
using System.Text;

namespace Lari.AI.Documents.Chunking;

internal static class ChunkingTextUtilities
{
    public static IReadOnlyList<TextChunk> ApplyOverlap(
        IReadOnlyList<TextChunk> chunks,
        int maxTokensPerChunk,
        int overlapTokens)
    {
        if (overlapTokens == 0 || chunks.Count < 2)
        {
            return chunks;
        }

        var result = new TextChunk[chunks.Count];
        result[0] = chunks[0];
        for (var index = 1; index < chunks.Count; index++)
        {
            var previous = chunks[index - 1];
            var current = chunks[index];
            var overlap = TakeLastApproximateTokens(previous.Content, overlapTokens);
            var combined = string.IsNullOrWhiteSpace(overlap)
                ? current.Content
                : $"{overlap}\n{current.Content}";

            // Never let overlap silently violate the configured budget. If
            // the current structural chunk is already full, it remains
            // unchanged and the next chunk still has deterministic content.
            result[index] = EstimateTokens(combined) <= maxTokensPerChunk
                ? current with
                {
                    Content = combined,
                    TokenCount = EstimateTokens(combined)
                }
                : current;
        }

        return result;
    }

    private static string TakeLastApproximateTokens(string text, int tokenCount)
    {
        if (tokenCount <= 0 || string.IsNullOrWhiteSpace(text)) return string.Empty;
        var words = text.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return string.Empty;

        var builder = new StringBuilder();
        var selected = 0;
        for (var index = words.Length - 1; index >= 0 && selected < tokenCount; index--)
        {
            if (builder.Length > 0) builder.Insert(0, ' ');
            builder.Insert(0, words[index]);
            selected += Math.Max(1, (int)Math.Ceiling(words[index].Length / 4d));
        }

        return builder.ToString();
    }

    private static int EstimateTokens(string text)
        => Math.Max(1, (int)Math.Ceiling(text.Length / 4d));
}
