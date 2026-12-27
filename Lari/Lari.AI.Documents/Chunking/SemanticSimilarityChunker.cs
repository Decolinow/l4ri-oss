using Lari.AI.Core.Billing;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Microsoft.Extensions.AI;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Documents;

/// <summary>
/// A semantic chunker that uses embeddings to find natural breakpoints in text.
/// It splits text into sentences and groups them based on cosine similarity of their embeddings.
/// When an <see cref="IEmbeddingUsageTracker"/> and tenant are provided, each embedding
/// call is attributed as <see cref="EmbeddingUsagePurpose.Chunking"/>.
/// </summary>
public class SemanticSimilarityChunker : ITextChunker
{
    /// <summary>Sentences embedded per request.</summary>
    internal const int EmbeddingBatchSize = 64;

    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddingGenerator;
    private readonly double _breakpointPercentileThreshold;
    private readonly IEmbeddingUsageTracker? _usageTracker;
    private readonly string? _tenantId;
    private readonly string? _embeddingModuleName;
    private readonly IModelCallUsageRecorder? _budgetGate;

    /// <summary>Creates the chunker.</summary>
    /// <param name="embeddingGenerator">Generator that embeds the sentences, one embedding per sentence, in requests of 64.</param>
    /// <param name="breakpointPercentileThreshold">Fraction from 0 to 1 (default 0.85): a break is placed where the distance between neighbouring sentences is at or above this percentile of all the distances, so a higher value gives fewer, longer chunks. It is validated when <see cref="ChunkAsync"/> runs, not here.</param>
    /// <param name="usageTracker">Receives the embedding token usage; usage is reported only when this and <paramref name="tenantId"/> are both set.</param>
    /// <param name="tenantId">Tenant the embedding usage is attributed to.</param>
    /// <param name="embeddingModuleName">Module name recorded with the usage; when <see langword="null"/> the provider name of <paramref name="embeddingGenerator"/> is used.</param>
    /// <param name="budgetGate">When set, every embedding request is held against the budgets of the ambient usage scope before it is made; a used-up budget throws <see cref="SupportingCallBlockedException"/>.</param>
    public SemanticSimilarityChunker(
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        double breakpointPercentileThreshold = 0.85,
        IEmbeddingUsageTracker? usageTracker = null,
        string? tenantId = null,
        string? embeddingModuleName = null,
        IModelCallUsageRecorder? budgetGate = null)
    {
        _budgetGate = budgetGate;
        _embeddingGenerator = embeddingGenerator;
        _breakpointPercentileThreshold = breakpointPercentileThreshold;
        _usageTracker = usageTracker;
        _tenantId = tenantId;
        _embeddingModuleName = embeddingModuleName;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The text is split into sentences after <c>.</c>, <c>!</c> or <c>?</c> followed by whitespace, each sentence is embedded (in requests of 64 sentences, with a cancellation check before each), and the cosine distance
    /// between neighbouring sentences decides where chunks break (see the constructor). A chunk is also closed when the next sentence would exceed the
    /// token budget (one token per four characters), and a sentence longer than the budget is cut into pieces by characters. Text with at most one
    /// sentence is cut by characters without calling the embedding model; the overlap is applied to those pieces as it is to the others, within the token budget. Each chunk records the character range of its own text in the input (<see cref="RagMetadataKeys.CharStart"/> and <see cref="RagMetadataKeys.CharEnd"/>, without the overlap).
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTokensPerChunk"/> is below 1, <paramref name="overlapTokens"/> is negative or not smaller than it, or the breakpoint percentile given to the constructor is outside 0 to 1.</exception>
    public async Task<IEnumerable<TextChunk>> ChunkAsync(
        string text,
        int maxTokensPerChunk,
        int overlapTokens = 0,
        CancellationToken cancellationToken = default)
    {
        if (maxTokensPerChunk < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTokensPerChunk));
        }

        if (overlapTokens < 0 || overlapTokens >= maxTokensPerChunk)
        {
            throw new ArgumentOutOfRangeException(nameof(overlapTokens));
        }

        // Written so that NaN is refused too.
        if (!(_breakpointPercentileThreshold >= 0 && _breakpointPercentileThreshold <= 1))
        {
            throw new ArgumentOutOfRangeException("breakpointPercentileThreshold", _breakpointPercentileThreshold, "The breakpoint percentile must be from 0 to 1.");
        }

        // 1. Split into sentences (simple punctuation based)
        var sentences = Regex.Split(text, @"(?<=[.!?])\s+")
                             .Where(s => !string.IsNullOrWhiteSpace(s))
                             .Select(s => s.Trim())
                             .ToList();

        if (sentences.Count <= 1)
        {
            return ChunkingTextUtilities.ApplyOverlap(Locate(text, SplitLongText(text, maxTokensPerChunk)), maxTokensPerChunk, overlapTokens);
        }

        // 2. Embed the sentences in batches: one request with every sentence of a long document is over the limit of a provider,
        // and each batch is a point where a cancelled ingestion stops and the usage is booked.
        var embeddings = new List<Embedding<float>>(sentences.Count);
        for (var offset = 0; offset < sentences.Count; offset += EmbeddingBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = sentences.GetRange(offset, Math.Min(EmbeddingBatchSize, sentences.Count - offset));
            // The request passes the budget check before it is made; the hold gives way to the usage recorded below.
            await using var hold = _budgetGate is null
                ? IModelCallUsageRecorder.NoHold.Instance
                : await _budgetGate.BeginCallAsync(
                    EmbeddingUsagePurpose.Chunking, batch.Sum(sentence => (long)sentence.Length) / 4 + 1, cancellationToken);
            var generated = await _embeddingGenerator.GenerateAsync(batch, cancellationToken: cancellationToken);
            if (generated.Count != batch.Count)
            {
                throw new InvalidOperationException(
                    $"The embedding model returned {generated.Count} embeddings for {batch.Count} sentences.");
            }

            embeddings.AddRange(generated);
            await ReportUsageAsync(generated, batch, cancellationToken);
        }

        // 3. Calculate Cosine Distances between adjacent sentences
        var distances = new List<double>();
        for (int i = 0; i < embeddings.Count - 1; i++)
        {
            var sim = CosineSimilarity(embeddings[i].Vector.Span, embeddings[i + 1].Vector.Span);
            distances.Add(1.0 - sim); // Distance = 1 - Similarity
        }

        // 4. Identify Breakpoints
        // We find distances higher than the X percentile.
        var thresholdIndex = Math.Clamp(
            (int)(distances.Count * _breakpointPercentileThreshold),
            0,
            distances.Count - 1);
        var threshold = distances.OrderBy(d => d).ElementAt(thresholdIndex);
        var breakpoints = new List<int>();
        for (int i = 0; i < distances.Count; i++)
        {
            if (distances[i] >= threshold)
            {
                breakpoints.Add(i + 1); // Break after sentence i
            }
        }

        // 5. Build Chunks. Sentences are packed up to the budget minus the room kept for the overlap (at most a quarter of the
        // budget), so the tokens carried over from the previous chunk still fit; packed to the full budget, a chunk had no room and
        // the overlap was silently dropped.
        var packBudget = maxTokensPerChunk - Math.Min(overlapTokens, maxTokensPerChunk / 4);
        var chunks = new List<TextChunk>();
        var currentChunkBuilder = new StringBuilder();
        var currentTokenCount = 0;

        for (int i = 0; i < sentences.Count; i++)
        {
            var sentence = sentences[i];
            var sentenceTokens = Math.Max(1, (int)Math.Ceiling(sentence.Length / 4d));

            if (sentenceTokens > maxTokensPerChunk)
            {
                if (currentChunkBuilder.Length > 0)
                {
                    chunks.Add(new TextChunk(
                        currentChunkBuilder.ToString().Trim(),
                        currentTokenCount));
                    currentChunkBuilder.Clear();
                    currentTokenCount = 0;
                }

                chunks.AddRange(SplitLongText(sentence, maxTokensPerChunk));
                continue;
            }

            if (currentTokenCount + sentenceTokens > packBudget && currentChunkBuilder.Length > 0)
            {
                chunks.Add(new TextChunk(currentChunkBuilder.ToString().Trim(), currentTokenCount));
                currentChunkBuilder.Clear();
                currentTokenCount = 0;
            }

            currentChunkBuilder.Append(sentence).Append(" ");
            currentTokenCount += sentenceTokens;

            if (breakpoints.Contains(i + 1))
            {
                chunks.Add(new TextChunk(currentChunkBuilder.ToString().Trim(), currentTokenCount));
                currentChunkBuilder.Clear();
                currentTokenCount = 0;
            }
        }

        if (currentChunkBuilder.Length > 0)
        {
            chunks.Add(new TextChunk(currentChunkBuilder.ToString().Trim(), currentTokenCount));
        }

        return ChunkingTextUtilities.ApplyOverlap(
            Locate(text, chunks),
            maxTokensPerChunk,
            overlapTokens);
    }

    // The chunks hold the characters of the text in order and differ only in whitespace, so each one is found by walking both
    // together from where the one before it ended. A chunk that cannot be found carries no range.
    private static IReadOnlyList<TextChunk> Locate(string text, IReadOnlyList<TextChunk> chunks)
    {
        var located = new List<TextChunk>(chunks.Count);
        var cursor = 0;
        foreach (var chunk in chunks)
        {
            int start = -1, position = cursor;
            var found = true;
            foreach (var character in chunk.Content)
            {
                if (char.IsWhiteSpace(character))
                {
                    continue;
                }

                while (position < text.Length && char.IsWhiteSpace(text[position]))
                {
                    position++;
                }

                if (position >= text.Length || text[position] != character)
                {
                    found = false;
                    break;
                }

                start = start < 0 ? position : start;
                position++;
            }

            if (!found || start < 0)
            {
                located.Add(chunk);
                continue;
            }

            cursor = position;
            located.Add(chunk with
            {
                Metadata = new Dictionary<string, object>
                {
                    [RagMetadataKeys.CharStart] = start,
                    [RagMetadataKeys.CharEnd] = position
                }
            });
        }

        return located;
    }

    private static IReadOnlyList<TextChunk> SplitLongText(
        string text,
        int maxTokensPerChunk)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var maxCharacters = Math.Max(1, maxTokensPerChunk * 4);
        var chunks = new List<TextChunk>();
        for (var offset = 0; offset < text.Length;)
        {
            var length = Math.Min(maxCharacters, text.Length - offset);
            var part = text.Substring(offset, length).Trim();
            if (part.Length > 0)
            {
                chunks.Add(new TextChunk(
                    part,
                    Math.Max(1, (int)Math.Ceiling(part.Length / 4d))));
            }

            offset += Math.Max(1, length);
            while (offset < text.Length && char.IsWhiteSpace(text[offset])) offset++;
        }

        return chunks;
    }

    private async Task ReportUsageAsync(
        GeneratedEmbeddings<Embedding<float>> embeddings,
        IReadOnlyList<string> inputs,
        CancellationToken cancellationToken)
    {
        if (_usageTracker is null || _tenantId is null)
        {
            return;
        }

        // A provider that reports no usage is booked at the estimate of one token per four characters, so the cost of the
        // chunking does not vanish from the ledger.
        var estimated = embeddings.Usage?.TotalTokenCount is null;
        var tokens = estimated
            ? (int)Math.Clamp(inputs.Sum(input => (long)Math.Ceiling(input.Length / 4d)), 0, int.MaxValue)
            : (int)Math.Clamp(embeddings.Usage!.TotalTokenCount!.Value, 0, int.MaxValue);

        await _usageTracker.TrackAsync(
            EmbeddingUsagePurpose.Chunking,
            _tenantId,
            tokens,
            moduleName: _embeddingModuleName
                ?? EmbeddingGeneratorMetadataExtensions.GetProviderName(_embeddingGenerator),
            model: embeddings.Count > 0 ? embeddings[0].ModelId : null,
            cancellationToken: cancellationToken,
            isEstimated: estimated);
    }

    private static double CosineSimilarity(ReadOnlySpan<float> vec1, ReadOnlySpan<float> vec2)
    {
        float dot = 0.0f;
        float mag1 = 0.0f;
        float mag2 = 0.0f;
        for (int i = 0; i < vec1.Length; i++)
        {
            dot += vec1[i] * vec2[i];
            mag1 += vec1[i] * vec1[i];
            mag2 += vec2[i] * vec2[i];
        }
        var denominator = Math.Sqrt(mag1) * Math.Sqrt(mag2);
        return denominator == 0 ? 0 : dot / denominator;
    }
}
