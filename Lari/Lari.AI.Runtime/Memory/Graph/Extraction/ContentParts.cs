namespace Lari.AI.Runtime.Memory.Graph.Extraction;

/// <summary>
/// Reads a long memory in parts. A model that has more to say than the caps of one answer (a memory of many sentences names more
/// than 12 entities) is asked again for each part of the memory, so nothing past the cap is lost and the answer is not refused. The
/// parts are runs of whole sentences taken from the memory itself, so every quote the model gives for a part is still a span of the
/// memory, and the code checks it against the whole text exactly as before.
/// </summary>
internal static class ContentParts
{
    /// <summary>The most parts one memory is read in.</summary>
    public const int MaximumParts = 6;

    /// <summary>A memory longer than this many characters is read in parts from the start: a model drops facts from a long text.</summary>
    public const int LongMemoryLength = 480;

    /// <summary>The length a part of a long memory aims at, in characters.</summary>
    public const int TargetPartLength = 320;

    /// <summary>How many parts a long memory is read in (at least two, at most <see cref="MaximumParts"/>).</summary>
    public static int PartsForLength(int length)
        => Math.Clamp((int)Math.Ceiling(length / (double)TargetPartLength), 2, MaximumParts);

    /// <summary>
    /// How many parts a memory needs when the model wrote <paramref name="written"/> items for a cap of <paramref name="cap"/>: each part
    /// should hold about three quarters of the cap, so a part has room.
    /// </summary>
    public static int PartsFor(int written, int cap)
        => Math.Clamp((int)Math.Ceiling(written / Math.Max(1.0, cap * 0.75)), 2, MaximumParts);

    /// <summary>
    /// Splits the text into at most <paramref name="count"/> runs of whole sentences of about the same length. Returns an empty list when the
    /// text has fewer than two sentences (there is nothing to split).
    /// </summary>
    public static IReadOnlyList<string> Split(string content, int count)
    {
        var sentences = new List<(int Start, int End)>();
        var index = 0;
        while (index < content.Length)
        {
            var (start, end) = StatementGuards.SentenceBounds(content, index);
            if (end > start)
            {
                sentences.Add((start, end));
            }

            index = end > index ? end : index + 1;
        }

        count = Math.Min(count, sentences.Count);
        if (count < 2)
        {
            return [];
        }

        var total = sentences.Sum(sentence => sentence.End - sentence.Start);
        var parts = new List<string>(count);
        var first = 0;
        var length = 0;
        for (var i = 0; i < sentences.Count; i++)
        {
            length += sentences[i].End - sentences[i].Start;
            var sentencesLeft = sentences.Count - 1 - i;
            var closes = count > 1 && (length >= total / (double)count || sentencesLeft <= count - 1);
            if (closes || i == sentences.Count - 1)
            {
                parts.Add(content[sentences[first].Start..sentences[i].End]);
                first = i + 1;
                total -= length;
                count--;
                length = 0;
                if (count == 0)
                {
                    break;
                }
            }
        }

        return parts;
    }

    /// <summary>
    /// Joins the answers of the parts into one: the references are renumbered per part so two parts never share one, and the counters add up.
    /// </summary>
    public static RawExtraction Merge(IReadOnlyList<RawExtraction> parts)
    {
        var entities = new List<RawEntity>();
        var relations = new List<RawRelation>();
        for (var i = 0; i < parts.Count; i++)
        {
            string Rename(string reference) => reference == Lari.AI.Core.Memory.Graph.MemoryGraphVocabulary.UserSubject ? reference : $"p{i + 1}{reference}";
            entities.AddRange(parts[i].Entities.Select(entity => entity with { Ref = Rename(entity.Ref) }));
            relations.AddRange(parts[i].Relations.Select(relation => relation with { Source = Rename(relation.Source), Target = Rename(relation.Target) }));
        }

        return new RawExtraction(entities, relations, parts.Sum(part => part.DroppedEntityType), parts.Sum(part => part.DroppedRelationType))
        {
            Parts = parts.Count
        };
    }
}
