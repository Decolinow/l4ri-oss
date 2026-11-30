using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.Samples.RetrievalLab;

/// <summary>
/// An offline <see cref="IEntityExtractor"/> that finds the entities of a lookup table (a name, a type and aliases) in a text, whole words only and
/// ignoring case. It stands in for the model call that real entity extraction needs: the library's extractor asks a chat model for a JSON
/// array of entities, and this one reads the same answer from a table, so an offline run is deterministic and free. The graph it builds is
/// therefore as good as the table, not as good as a model.
/// </summary>
public sealed class LookupEntityExtractor : IEntityExtractor
{
    private readonly List<(string Name, string Type, string Normalized, Regex Pattern)> _entities = [];

    /// <summary>Creates the extractor from <c>(name, type, aliases)</c> rows.</summary>
    public LookupEntityExtractor(IEnumerable<(string Name, string Type, string[] Aliases)> entities)
    {
        foreach (var (name, type, aliases) in entities)
        {
            var spellings = new[] { name }.Concat(aliases).Select(Regex.Escape);
            _entities.Add((name, type, Normalize(name),
                new Regex($@"(?<![\p{{L}}\p{{N}}])(?:{string.Join('|', spellings)})(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
        }
    }

    /// <summary>Reads <c>entities.json</c>: an array of <c>{ name, type, aliases }</c>.</summary>
    public static LookupEntityExtractor FromFile(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return new LookupEntityExtractor(document.RootElement.EnumerateArray().Select(item => (
            item.GetProperty("name").GetString() ?? string.Empty,
            item.GetProperty("type").GetString() ?? "entity",
            item.TryGetProperty("aliases", out var aliases) ? aliases.EnumerateArray().Select(alias => alias.GetString() ?? string.Empty).ToArray() : [])));
    }

    /// <inheritdoc />
    public string Name => "LookupEntityExtractor";

    /// <inheritdoc />
    public Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<GraphEntity> found = string.IsNullOrWhiteSpace(content)
            ? []
            : _entities
                .Where(entity => entity.Pattern.IsMatch(content))
                .Select(entity => new GraphEntity($"{entity.Type}:{entity.Normalized}", entity.Name, entity.Type, entity.Normalized))
                .ToList();
        return Task.FromResult(found);
    }

    private static string Normalize(string name) => string.Join(' ', name.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>
/// Adds the title and the document id to the results of a graph backend. The library's <c>GraphRetrievalBackend</c> returns the chunk id,
/// the chunk index and the section, but nothing that names the document (the graph port returns chunks, not documents), so a chunk that only
/// the graph found would have no title and the lab could not key it as <c>title#chunk</c>. The chunk id is <c>&lt;documentId&gt;-&lt;chunkIndex&gt;</c>;
/// the lab knows each document's title from the ingest.
/// </summary>
public sealed class TitledGraphBackend : IGraphRetrievalBackend
{
    private readonly IGraphRetrievalBackend _inner;
    private readonly IReadOnlyDictionary<string, string> _titles;

    /// <summary>Creates the decorator. <paramref name="titles"/> maps a document id to its title and is read on every search, so it can be filled after the ingest.</summary>
    public TitledGraphBackend(IGraphRetrievalBackend inner, IReadOnlyDictionary<string, string> titles)
    {
        _inner = inner;
        _titles = titles;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RankedResult>> SearchAsync(
        string tenantId, string query, int limit, Guid? collectionId = null, CancellationToken cancellationToken = default)
    {
        var results = await _inner.SearchAsync(tenantId, query, limit, collectionId, cancellationToken);
        return results.Select(result =>
        {
            var documentId = result.Id.Length > 36 ? result.Id[..36] : string.Empty;
            if (!_titles.TryGetValue(documentId, out var title))
            {
                return result;
            }

            var metadata = new Dictionary<string, object>(result.Metadata ?? new Dictionary<string, object>())
            {
                [RagMetadataKeys.DocumentId] = documentId,
                [RagMetadataKeys.Title] = title
            };
            return result with { Metadata = metadata };
        }).ToList();
    }
}

/// <summary>How long a graph search takes. A lab run raises it past the graph budget to show the vector-only fallback.</summary>
public sealed class GraphLatency
{
    private int _timeouts;

    /// <summary>The delay added to every graph search (zero: none). The delay honours cancellation, like a slow database call.</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;

    /// <summary>How many graph searches were cut short while waiting (the search budget cancelled them).</summary>
    public int Timeouts => _timeouts;

    internal void CountTimeout() => Interlocked.Increment(ref _timeouts);
}

/// <summary>
/// Wraps a graph retrieval backend and waits <see cref="GraphLatency.Delay"/> before it answers. A wait that is cancelled (the search budget of
/// <c>HybridSearchConfig.GraphTimeoutMilliseconds</c> ran out) is counted and logged here, because the management service logs its own
/// "budget exceeded" warning to a logger that is never injected (see the guide), so the library's line cannot be observed.
/// </summary>
public sealed class LatencyGraphBackend : IGraphRetrievalBackend
{
    private readonly IGraphRetrievalBackend _inner;
    private readonly GraphLatency _latency;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;

    /// <summary>Creates the wrapper.</summary>
    public LatencyGraphBackend(IGraphRetrievalBackend inner, GraphLatency latency, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        _inner = inner;
        _latency = latency;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RankedResult>> SearchAsync(
        string tenantId, string query, int limit, Guid? collectionId = null, CancellationToken cancellationToken = default)
    {
        if (_latency.Delay > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(_latency.Delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                _latency.CountTimeout();
                if (_logger is not null)
                {
                    Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(_logger, "Graph search exceeded its latency budget and was cancelled");
                }

                throw;
            }
        }

        return await _inner.SearchAsync(tenantId, query, limit, collectionId, cancellationToken);
    }
}
