using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Retrieval.EntityExtraction;

/// <summary>
/// Entity extraction backed by the configured chat model (zero external dependency, works with any provider), tuned to keep
/// the document graph small and cheap:
/// <list type="bullet">
/// <item>The prompt asks only for named entities worth linking across documents and lists what to leave out.</item>
/// <item>For a document, chunks without prose (very short, mostly code, tables or inline identifiers) are not sent, and the
/// others are sent several to a call (<see cref="EntityExtractionOptions.BatchSize"/>), the model answering per chunk number
/// in compact JSON. A batch answer that cannot be read falls back to one call for each unreadable chunk.</item>
/// <item>Whatever the model returns goes through <see cref="EntityQualityFilter"/> (file names, paths, code identifiers,
/// generic words and so on are dropped, the type is mapped onto a small vocabulary) and is capped per chunk.</item>
/// <item>For a document, an entity that is not a person, organization, product or location stays only when it is extracted
/// from at least <see cref="EntityExtractionOptions.MinMentions"/> chunks (1 for a document of at most <see cref="SmallDocumentChunks"/> chunks).</item>
/// </list>
/// Names are normalized (trim, lowercase, collapse whitespace) into <see cref="GraphEntity.NormalizedName"/>, the tenant-scoped
/// dedup key the graph adapter <c>MERGE</c>s on, so repeated extraction converges on one <c>:Entity</c> node per spelling.
/// A single text (a query) is one call with the same prompt and filter, without the skip and mention rules.
/// </summary>
public sealed class ChatModelEntityExtractor : IEntityExtractor
{
    private static readonly Regex NamePattern = new(
        "\"name\"\\s*:\\s*\"([^\"]+)\"",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TypePattern = new(
        "\"type\"\\s*:\\s*\"([^\"]+)\"",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CodeFencePattern = new(
        @"(```|~~~)[\s\S]*?(\1|\z)",
        RegexOptions.Compiled);

    private static readonly Regex UrlPattern = new(@"https?://\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TableRowPattern = new(@"^[ \t]*\|.*$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex InlineCodePattern = new(@"`[^`\n]*`", RegexOptions.Compiled);
    private static readonly Regex BlankRunPattern = new(@"\n\s*\n\s*\n+", RegexOptions.Compiled);

    private static readonly JsonDocumentOptions LenientJson = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private readonly IChatClient _chatClient;
    private readonly IModelCallUsageRecorder? _usageRecorder;
    private readonly EntityExtractionOptions _options;
    private readonly ILogger? _logger;

    /// <inheritdoc />
    public string Name => "ChatModelEntityExtractor";

    /// <summary>
    /// Creates the extractor over the chat client; the usage recorder, options and logger are optional.
    /// </summary>
    public ChatModelEntityExtractor(
        IChatClient chatClient,
        IModelCallUsageRecorder? usageRecorder = null,
        EntityExtractionOptions? options = null,
        ILogger? logger = null)
    {
        _chatClient = chatClient;
        _usageRecorder = usageRecorder;
        _options = (options ?? new EntityExtractionOptions()).Normalized();
        _logger = logger;
    }

    /// <summary>One text (a query, or one chunk): one model call, filtered and capped, with no skip and no mention rule.</summary>
    public async Task<IReadOnlyList<GraphEntity>> ExtractAsync(
        string content,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<GraphEntity>();
        }

        var prepared = Truncate(PrepareText(content), _options.MaxBatchCharacters);
        if (prepared.Length == 0)
        {
            return Array.Empty<GraphEntity>();
        }

        return await ExtractOneAsync(prepared, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IReadOnlyList<GraphEntity>>> ExtractDocumentAsync(
        IReadOnlyList<string> chunks,
        string? tenantId,
        int maxParallelism,
        CancellationToken cancellationToken)
    {
        var perChunk = new IReadOnlyList<GraphEntity>[chunks.Count];
        Array.Fill(perChunk, Array.Empty<GraphEntity>());

        var eligible = new List<(int Index, string Text)>();
        for (var i = 0; i < chunks.Count; i++)
        {
            if (CanCarryEntities(chunks[i], _options.MinChunkCharacters))
            {
                eligible.Add((i, Truncate(PrepareText(chunks[i]), _options.MaxBatchCharacters)));
            }
        }

        var batches = BuildBatches(eligible, _options.BatchSize, _options.MaxBatchCharacters);
        var fallbackCalls = 0;
        await Parallel.ForEachAsync(
            batches,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxParallelism), CancellationToken = cancellationToken },
            async (batch, token) =>
            {
                var parsed = await ExtractBatchAsync(batch.Select(item => item.Text).ToArray(), token);
                for (var slot = 0; slot < batch.Count; slot++)
                {
                    if (parsed[slot] is null)
                    {
                        // An unreadable (or cut) batch answer costs one more call for this chunk.
                        Interlocked.Increment(ref fallbackCalls);
                    }

                    perChunk[batch[slot].Index] = parsed[slot]
                        ?? await ExtractOneAsync(batch[slot].Text, token);
                }
            });

        if (fallbackCalls > 0)
        {
            // Counts only: never chunk text or model output. A high ratio means the model does not answer the batch format.
            _logger?.LogInformation(
                "Entity extraction asked again for {FallbackCalls} of {EligibleChunks} chunks in {Batches} batches because the batch answer could not be read.",
                fallbackCalls, eligible.Count, batches.Count);
        }

        return ApplyMinMentions(perChunk, EffectiveMinMentions(chunks.Count, _options.MinMentions));
    }

    /// <summary>Documents of at most this many chunks keep every entity that passes the quality filter (one mention is all they can have).</summary>
    internal const int SmallDocumentChunks = 2;

    /// <summary>The mention threshold of a document: 1 for a small document (see <see cref="SmallDocumentChunks"/>), otherwise the configured value.</summary>
    internal static int EffectiveMinMentions(int chunkCount, int configuredMinMentions)
        => chunkCount <= SmallDocumentChunks ? 1 : Math.Max(1, configuredMinMentions);

    /// <summary>
    /// Keeps, per document, the entities that are named (person, organization, product, location) or extracted from at least
    /// <paramref name="minMentions"/> chunks. An entity's type is the one the model gave it most often in the document
    /// (a named type wins a tie), applied to every chunk that mentions it.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<GraphEntity>> ApplyMinMentions(
        IReadOnlyList<IReadOnlyList<GraphEntity>> perChunk,
        int minMentions)
    {
        var chunksByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var typeVotes = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var entities in perChunk)
        {
            foreach (var entity in entities.DistinctBy(e => e.NormalizedName))
            {
                chunksByName[entity.NormalizedName] = chunksByName.GetValueOrDefault(entity.NormalizedName) + 1;
                if (!typeVotes.TryGetValue(entity.NormalizedName, out var votes))
                {
                    typeVotes[entity.NormalizedName] = votes = new Dictionary<string, int>(StringComparer.Ordinal);
                }

                votes[entity.Type] = votes.GetValueOrDefault(entity.Type) + 1;
            }
        }

        var resolvedTypes = typeVotes.ToDictionary(
            pair => pair.Key,
            pair => pair.Value
                .OrderByDescending(vote => vote.Value)
                .ThenByDescending(vote => EntityQualityFilter.IsNamedType(vote.Key))
                .ThenBy(vote => vote.Key, StringComparer.Ordinal)
                .First().Key,
            StringComparer.Ordinal);

        return perChunk
            .Select(entities => (IReadOnlyList<GraphEntity>)entities
                .Where(entity => EntityQualityFilter.IsNamedType(resolvedTypes[entity.NormalizedName])
                    || chunksByName[entity.NormalizedName] >= minMentions)
                .Select(entity => entity.Type == resolvedTypes[entity.NormalizedName]
                    ? entity
                    : entity with { Type = resolvedTypes[entity.NormalizedName] })
                .ToList())
            .ToArray();
    }

    /// <summary>
    /// True when the chunk has enough prose to carry entities: after fenced code, table rows, inline code and URLs are removed,
    /// at least <paramref name="minCharacters"/> characters remain.
    /// </summary>
    public static bool CanCarryEntities(string? content, int minCharacters)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var prose = CodeFencePattern.Replace(content, " ");
        prose = TableRowPattern.Replace(prose, " ");
        prose = InlineCodePattern.Replace(prose, " ");
        prose = UrlPattern.Replace(prose, " ");
        prose = Regex.Replace(prose, @"[^\p{L}\p{N}]+", " ").Trim();
        return prose.Length >= Math.Max(1, minCharacters);
    }

    /// <summary>The chunk text sent to the model: fenced code blocks and URLs are removed, they only carry identifiers.</summary>
    internal static string PrepareText(string content)
    {
        var text = CodeFencePattern.Replace(content, "\n");
        text = UrlPattern.Replace(text, string.Empty);
        text = BlankRunPattern.Replace(text.Replace("\r\n", "\n"), "\n\n");
        return text.Trim();
    }

    private static string Truncate(string text, int maxCharacters)
        => text.Length <= maxCharacters ? text : text[..maxCharacters];

    internal static List<List<(int Index, string Text)>> BuildBatches(
        IReadOnlyList<(int Index, string Text)> eligible,
        int batchSize,
        int maxCharacters)
    {
        var batches = new List<List<(int Index, string Text)>>();
        var current = new List<(int Index, string Text)>();
        var used = 0;
        foreach (var item in eligible)
        {
            if (current.Count > 0 && (current.Count >= batchSize || used + item.Text.Length > maxCharacters))
            {
                batches.Add(current);
                current = [];
                used = 0;
            }

            current.Add(item);
            used += item.Text.Length;
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }

    private async Task<IReadOnlyList<GraphEntity>> ExtractOneAsync(string text, CancellationToken cancellationToken)
    {
        var responseText = await CallModelAsync([text], cancellationToken);
        var parsed = ParseBatch(responseText, 1, _options.MaxEntitiesPerChunk);
        return parsed[0] ?? ParseEntities(responseText, _options.MaxEntitiesPerChunk);
    }

    private async Task<IReadOnlyList<GraphEntity>?[]> ExtractBatchAsync(string[] texts, CancellationToken cancellationToken)
    {
        if (texts.Length == 1)
        {
            return [await ExtractOneAsync(texts[0], cancellationToken)];
        }

        var responseText = await CallModelAsync(texts, cancellationToken);
        return ParseBatch(responseText, texts.Length, _options.MaxEntitiesPerChunk);
    }

    private async Task<string> CallModelAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        var options = new ChatOptions
        {
            // No sampling parameters: newer API versions of some providers refuse temperature, top_p and top_k. The answer is short
            // structured JSON, so reasoning is switched off: thinking tokens would count against the small output cap and could
            // cut the answer off before any text.
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None },
            MaxOutputTokens = 48 + texts.Count * _options.MaxEntitiesPerChunk * 16
        };
        var prompt = BuildPrompt(texts, _options.MaxEntitiesPerChunk);
        // The budget is checked before the call: a used-up budget throws SupportingCallBlockedException, which the
        // ingestion turns into graph_incomplete and the query-time callers into the vector order.
        await using var hold = await SupportingModelCalls.BeginAsync(
            _usageRecorder, EmbeddingUsagePurpose.EntityExtraction, SupportingModelCalls.Estimate(prompt, options.MaxOutputTokens ?? 0), cancellationToken);
        var response = await _chatClient.GetResponseAsync(
            prompt,
            options,
            cancellationToken);
        await SupportingModelCalls.ReportAsync(
            _usageRecorder, EmbeddingUsagePurpose.EntityExtraction, _chatClient, response, cancellationToken, inputCharacters: prompt.Length);
        return response.Text;
    }

    /// <summary>
    /// Reads a batch answer <c>{"1":[["Name","type"],...],"2":[]}</c>. A slot is <c>null</c> when the answer has no usable
    /// array for that chunk (so the caller asks again for that chunk alone); an empty array is a valid "no entities".
    /// A bare array is accepted for a single chunk, items as <c>["name","type"]</c>, <c>{"name","type"}</c> or a name.
    /// </summary>
    internal static IReadOnlyList<GraphEntity>?[] ParseBatch(string? responseText, int chunkCount, int maxEntities)
    {
        var result = new IReadOnlyList<GraphEntity>?[chunkCount];
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return result;
        }

        var start = responseText.IndexOfAny(['{', '[']);
        if (start < 0)
        {
            return result;
        }

        var end = responseText.LastIndexOf(responseText[start] == '{' ? '}' : ']');
        if (end <= start)
        {
            return result;
        }

        try
        {
            using var document = JsonDocument.Parse(responseText[start..(end + 1)], LenientJson);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array && chunkCount == 1)
            {
                result[0] = ReadItems(root, maxEntities);
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                for (var i = 0; i < chunkCount; i++)
                {
                    if (root.TryGetProperty((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), out var items)
                        && items.ValueKind == JsonValueKind.Array)
                    {
                        result[i] = ReadItems(items, maxEntities);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Unreadable: every slot stays null.
        }

        return result;
    }

    private static IReadOnlyList<GraphEntity> ReadItems(JsonElement items, int maxEntities)
    {
        var pairs = new List<(string Name, string? Type)>();
        foreach (var item in items.EnumerateArray())
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.String:
                    pairs.Add((item.GetString() ?? string.Empty, null));
                    break;
                case JsonValueKind.Array:
                    var parts = item.EnumerateArray().ToArray();
                    if (parts.Length > 0 && parts[0].ValueKind == JsonValueKind.String)
                    {
                        pairs.Add((parts[0].GetString() ?? string.Empty,
                            parts.Length > 1 && parts[1].ValueKind == JsonValueKind.String ? parts[1].GetString() : null));
                    }

                    break;
                case JsonValueKind.Object:
                    string? name = null;
                    string? type = null;
                    foreach (var property in item.EnumerateObject())
                    {
                        if (property.Value.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        if (property.Name.Equals("name", StringComparison.OrdinalIgnoreCase))
                        {
                            name = property.Value.GetString();
                        }
                        else if (property.Name.Equals("type", StringComparison.OrdinalIgnoreCase))
                        {
                            type = property.Value.GetString();
                        }
                    }

                    if (name is not null)
                    {
                        pairs.Add((name, type));
                    }

                    break;
            }
        }

        return BuildEntities(pairs, maxEntities);
    }

    /// <summary>Last resort for an answer that is not JSON: pulls <c>"name"</c> / <c>"type"</c> pairs out of the text.</summary>
    internal static IReadOnlyList<GraphEntity> ParseEntities(string? responseText, int maxEntities = 8)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return Array.Empty<GraphEntity>();
        }

        var names = NamePattern.Matches(responseText).Select(match => match.Groups[1].Value).ToArray();
        var types = TypePattern.Matches(responseText).Select(match => match.Groups[1].Value).ToArray();
        var pairs = names.Select((name, i) => (name, i < types.Length ? types[i] : (string?)null)).ToList();
        return BuildEntities(pairs, maxEntities);
    }

    /// <summary>Filters, types, deduplicates (by normalized name) and caps a chunk's raw (name, type) pairs.</summary>
    internal static IReadOnlyList<GraphEntity> BuildEntities(IEnumerable<(string Name, string? Type)> pairs, int maxEntities)
    {
        var entities = new List<GraphEntity>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rawName, rawType) in pairs)
        {
            if (entities.Count >= maxEntities)
            {
                break;
            }

            if (RejectsName(rawName, rawType))
            {
                continue;
            }

            var name = EntityQualityFilter.Clean(rawName);
            var normalized = NormalizeName(name);
            if (normalized.Length == 0 || !seen.Add(normalized))
            {
                continue;
            }

            entities.Add(new GraphEntity(
                $"entity-{normalized.Replace(' ', '-')}",
                name,
                EntityQualityFilter.NormalizeType(rawType),
                normalized));
        }

        return entities;
    }

    /// <summary>Whether the filter rejects the name; a name the filter cannot judge is rejected, so it never fails the document.</summary>
    private static bool RejectsName(string rawName, string? rawType)
    {
        try
        {
            return EntityQualityFilter.RejectReason(rawName, rawType) is not null;
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentException)
        {
            return true;
        }
    }

    internal static string NormalizeName(string name)
    {
        var trimmed = name.Trim();
        trimmed = trimmed.Trim(
            '"', '\'', '(', ')', '[', ']', '{', '}', '<', '>',
            ',', '.', ';', ':', '!', '?', '-', '_', '*', '`');
        return Regex.Replace(trimmed, @"\s+", " ").ToLowerInvariant();
    }

    /// <summary>What is worth extracting.</summary>
    internal const string Instructions =
        "Extract entities for a knowledge graph that links documents through the entities they share. Keep only " +
        "named things worth linking across documents: people, organizations, products and services, named " +
        "technologies, frameworks, protocols and standards, locations, and central domain concepts.\n" +
        "Never extract: file names or paths, URLs, code identifiers (classes, methods, variables, namespaces, " +
        "packages), configuration keys or environment variables, headings, version numbers, generic words, or " +
        "common acronyms (HTTP, JSON, API).";

    internal static string BuildPrompt(IReadOnlyList<string> texts, int maxEntities)
    {
        var prompt = new StringBuilder();
        prompt.AppendLine(Instructions);
        // The rest is the format of the answer, which the parser reads.
        prompt.AppendLine(
            $"At most {maxEntities} entities per passage, the most important first, named as written without versions. " +
            "Type is one of: person, organization, product, technology, location, concept.");
        prompt.AppendLine(
            "Answer with compact JSON only (no prose, no code fence): an object keyed by passage number, each value a " +
            "list of [name,type] pairs, [] when a passage has none. " +
            "Example: {\"1\":[[\"Anthropic\",\"organization\"],[\"Kubernetes\",\"technology\"]],\"2\":[]}");
        for (var i = 0; i < texts.Count; i++)
        {
            prompt.AppendLine();
            prompt.Append('[').Append(i + 1).AppendLine("]");
            prompt.AppendLine(texts[i]);
        }

        return prompt.ToString();
    }
}
