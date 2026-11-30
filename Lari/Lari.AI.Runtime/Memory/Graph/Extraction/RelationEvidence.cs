using Lari.AI.Core.Memory.Graph;

namespace Lari.AI.Runtime.Memory.Graph.Extraction;

/// <summary>One endpoint of a relation as the evidence check sees it: the entity, its type and every name the memory uses for it.</summary>
public sealed record EvidenceEndpoint(string Id, string Type, IReadOnlyList<string> Names);

/// <summary>
/// The evidence of a relation. A model often quotes only the clause with the verb ("e usa Kafka", "o Carlos Mendes trabalha lá") and
/// leaves the name of one endpoint out of it. The relation is not lost for that: when the quote is in the text and the missing name
/// stands in the same sentence, the evidence is widened to the stretch of text that holds the quote and the name, and the code, not the
/// model, decides what that stretch is. The widening is refused when the result would be longer than a quote may be, or when another
/// entity of the same type as the missing endpoint stands in it (the sentence then has two candidates and the code cannot tell which one
/// the model meant). The statement guards (instruction, question, hedge) run on the widened stretch.
/// </summary>
public static class RelationEvidence
{
    /// <summary>
    /// The evidence that holds every endpoint, the quote itself when it already does, a widened stretch of its sentence when it does not
    /// and that is safe, <see langword="null"/> otherwise.
    /// </summary>
    /// <param name="content">The memory text.</param>
    /// <param name="quote">The located quote of the relation.</param>
    /// <param name="endpoints">The entities the relation needs in its evidence (the user is not one).</param>
    /// <param name="others">The other entities of the memory, to detect an ambiguous sentence.</param>
    /// <param name="acceptedTypes">The entity types the relation accepts in the role of an endpoint (subject or object).</param>
    public static Evidence? Cover(
        string content,
        Evidence quote,
        IReadOnlyList<EvidenceEndpoint> endpoints,
        IReadOnlyList<EvidenceEndpoint> others,
        Func<EvidenceEndpoint, IReadOnlyCollection<string>> acceptedTypes)
    {
        var foldedQuote = TextFolding.FoldWithMap(quote.Quote).Text;
        var missing = endpoints.Where(endpoint => !Contains(foldedQuote, endpoint)).ToList();
        if (missing.Count == 0)
        {
            return quote;
        }

        // The quote of the model already holds another entity that could play the missing role ("a Acme usa Docker" for
        // "Pedro uses Docker"): the model most likely meant that entity, so the name is not fetched from elsewhere in the sentence.
        var endpointIds = endpoints.Select(endpoint => endpoint.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var endpoint in missing)
        {
            var accepted = acceptedTypes(endpoint);
            if (others.Any(other => !endpointIds.Contains(other.Id) && accepted.Contains(other.Type) && Contains(foldedQuote, other)))
            {
                return null;
            }
        }

        var (sentenceStart, sentenceEnd) = StatementGuards.SentenceBounds(content, quote.Start);
        sentenceStart = Math.Min(sentenceStart, quote.Start);
        sentenceEnd = Math.Max(sentenceEnd, quote.End);
        var sentence = TextFolding.FoldWithMap(content[sentenceStart..sentenceEnd]);

        var start = quote.Start;
        var end = quote.End;
        foreach (var endpoint in missing)
        {
            var nearest = NearestMention(sentence, sentenceStart, endpoint, quote);
            if (nearest is null)
            {
                return null;
            }

            start = Math.Min(start, nearest.Value.Start);
            end = Math.Max(end, nearest.Value.End);
        }

        if (end - start > EvidenceLocator.MaximumQuoteLength)
        {
            return null;
        }

        var span = TextFolding.FoldWithMap(content[start..end]).Text;
        foreach (var endpoint in missing)
        {
            if (others.Any(other => other.Type == endpoint.Type && !endpointIds.Contains(other.Id) && Contains(span, other)))
            {
                return null;
            }
        }

        return new Evidence(content[start..end], start, end, GroundingKind.Normalised);
    }

    /// <summary>Whether the folded text holds one of the names of the endpoint on token boundaries.</summary>
    public static bool Contains(string foldedText, EvidenceEndpoint endpoint)
        => endpoint.Names.Any(name => TextFolding.ContainsFolded(foldedText, TextFolding.Fold(name)));

    private static (int Start, int End)? NearestMention(FoldedText sentence, int sentenceStart, EvidenceEndpoint endpoint, Evidence quote)
    {
        (int Start, int End)? best = null;
        var bestDistance = int.MaxValue;
        foreach (var name in endpoint.Names)
        {
            var folded = TextFolding.Fold(name);
            if (folded.Length == 0)
            {
                continue;
            }

            var from = 0;
            while (from <= sentence.Text.Length - folded.Length)
            {
                var index = sentence.Text.IndexOf(folded, from, StringComparison.Ordinal);
                if (index < 0)
                {
                    break;
                }

                var bounded = (index == 0 || sentence.Text[index - 1] == ' ')
                    && (index + folded.Length == sentence.Text.Length || sentence.Text[index + folded.Length] == ' ');
                if (bounded)
                {
                    var start = sentenceStart + sentence.Starts[index];
                    var end = sentenceStart + sentence.Ends[index + folded.Length - 1];
                    var distance = end <= quote.Start ? quote.Start - end : start >= quote.End ? start - quote.End : 0;
                    if (distance < bestDistance)
                    {
                        best = (start, end);
                        bestDistance = distance;
                    }
                }

                from = index + 1;
            }
        }

        return best;
    }
}
