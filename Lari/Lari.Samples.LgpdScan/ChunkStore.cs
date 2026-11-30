using System.Security.Cryptography;
using System.Text;

namespace Lari.Samples.LgpdScan;

/// <summary>A candidate as the agent sees it: an id, the category and tier, the range inside the chunk, a masked excerpt and nothing of the value.</summary>
/// <param name="Id">Run-local id such as <c>c0003-2</c>.</param>
/// <param name="Candidate">Category, tier and range.</param>
/// <param name="Ordinal">1-based position among the distinct values of this category in the file, in document order. Two chunks that repeat a value (overlap) give it the same ordinal.</param>
/// <param name="Excerpt">Context with every candidate replaced by its placeholder.</param>
public sealed record CandidateEntry(string Id, PersonalDataCandidate Candidate, int Ordinal, string Excerpt);

/// <summary>One chunk held in process: its text, where it came from and its candidates.</summary>
/// <param name="Id">Run-local id such as <c>c0003</c>.</param>
/// <param name="File">The file name.</param>
/// <param name="Index">The chunk index inside the file.</param>
/// <param name="Section">The nearest heading above the first candidate, or null.</param>
/// <param name="Page">The page label (<c>3</c> or <c>3-4</c>) when the format has pages, else null.</param>
/// <param name="Text">The chunk text (raw; never leaves the process except in inline mode).</param>
/// <param name="Candidates">The detector's candidates.</param>
public sealed record ChunkEntry(
    string Id, string File, int Index, string? Section, string? Page, string Text, IReadOnlyList<CandidateEntry> Candidates)
{
    /// <summary>The raw value of a candidate (used only to check that a rationale does not quote it).</summary>
    public string ValueOf(CandidateEntry entry) => Text[entry.Candidate.Start..entry.Candidate.End];
}

/// <summary>
/// The chunks of a scan, kept in process. The agent never receives a value from here: it gets chunk and candidate ids and masked
/// excerpts. The store hands out ordinals so that the same value seen in two overlapping chunks is one finding.
/// </summary>
public sealed class ChunkStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ChunkEntry> _chunks = new(StringComparer.Ordinal);
    private readonly Dictionary<(string File, string Category, string Hash), int> _ordinals = new();
    private readonly Dictionary<(string File, string Category), int> _counters = new();
    private readonly PersonalDataDetector _detector;

    /// <summary>Creates a store that detects with <paramref name="detector"/>.</summary>
    public ChunkStore(PersonalDataDetector detector) => _detector = detector;

    /// <summary>Every chunk in the order it was added.</summary>
    public IReadOnlyList<ChunkEntry> Chunks
    {
        get
        {
            lock (_gate)
            {
                return _chunks.Values.OrderBy(chunk => chunk.Id, StringComparer.Ordinal).ToList();
            }
        }
    }

    /// <summary>Adds a chunk, runs the detector on it and returns the entry.</summary>
    public ChunkEntry Add(string file, int index, string text, string? page)
    {
        var candidates = _detector.Detect(text);
        lock (_gate)
        {
            var id = $"c{_chunks.Count + 1:0000}";
            var entries = new List<CandidateEntry>();
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                var hash = Hash(PersonalDataDetector.Normalize(candidate.Category, text[candidate.Start..candidate.End]));
                if (!_ordinals.TryGetValue((file, candidate.Category, hash), out var ordinal))
                {
                    var counterKey = (file, candidate.Category);
                    ordinal = _counters.GetValueOrDefault(counterKey) + 1;
                    _counters[counterKey] = ordinal;
                    _ordinals[(file, candidate.Category, hash)] = ordinal;
                }

                entries.Add(new CandidateEntry(
                    $"{id}-{i + 1}", candidate, ordinal, PersonalDataDetector.Excerpt(text, candidate, candidates)));
            }

            var entry = new ChunkEntry(id, file, index, SectionAt(text, candidates.FirstOrDefault()?.Start ?? 0), page, text, entries);
            _chunks[id] = entry;
            return entry;
        }
    }

    /// <summary>The chunk with this id, or null.</summary>
    public ChunkEntry? Get(string chunkId)
    {
        lock (_gate)
        {
            return _chunks.GetValueOrDefault(chunkId);
        }
    }

    /// <summary>The text a masked-mode model receives: every candidate replaced by its placeholder.</summary>
    public static string MaskedText(ChunkEntry chunk) => PersonalDataDetector.Mask(chunk.Text, chunk.Candidates.Select(entry => entry.Candidate).ToList());

    private static string? SectionAt(string text, int offset)
    {
        string? section = null;
        foreach (var line in text[..Math.Min(offset, text.Length)].Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('#'))
            {
                section = trimmed.TrimStart('#').Trim();
            }
        }

        return string.IsNullOrEmpty(section) ? null : section;
    }

    private static string Hash(string normalized) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
}
