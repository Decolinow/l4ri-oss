using System.Globalization;
using Lari.AI.Core.Documents.Domain;

namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// The source location of a chunk, read from its metadata (<see cref="RagMetadataKeys.PageStart"/>,
/// <see cref="RagMetadataKeys.PageEnd"/>, <see cref="RagMetadataKeys.CharStart"/>, <see cref="RagMetadataKeys.CharEnd"/>).
/// Chunks stored before these keys existed have none of them and yield an empty location.
/// </summary>
public readonly record struct RagChunkLocation(int? PageStart, int? PageEnd, int? CharStart, int? CharEnd)
{
    /// <summary>True when no page and no character range is known.</summary>
    public bool IsEmpty => PageStart is null && PageEnd is null && CharStart is null && CharEnd is null;

    /// <summary>
    /// Page label for a citation: <c>3</c> for one page, <c>3-4</c> for a chunk spanning two, or null when the chunk has
    /// no page (a format without pages, or a chunk stored before pages were recorded).
    /// </summary>
    public string? PageLabel
    {
        get
        {
            var start = PageStart ?? PageEnd;
            var end = PageEnd ?? PageStart;
            if (start is null || end is null)
            {
                return null;
            }

            return start == end
                ? start.Value.ToString(CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{start}-{end}");
        }
    }

    /// <summary>
    /// Reads the location from chunk metadata. Stores return the numbers as int, long, string or a JSON element, so each
    /// value is read through its text form; an absent or unparseable key is simply unknown.
    /// </summary>
    public static RagChunkLocation FromMetadata(IDictionary<string, object>? metadata)
        => metadata is null
            ? default
            : new RagChunkLocation(
                Read(metadata, RagMetadataKeys.PageStart),
                Read(metadata, RagMetadataKeys.PageEnd),
                Read(metadata, RagMetadataKeys.CharStart),
                Read(metadata, RagMetadataKeys.CharEnd));

    /// <summary>
    /// The page that holds character <paramref name="offset"/>, from the page spans of a document; null when the document
    /// has no page spans or the offset lies outside every span.
    /// </summary>
    public static int? PageAt(IReadOnlyList<SourceSpan>? spans, int offset)
    {
        if (spans is null)
        {
            return null;
        }

        foreach (var span in spans)
        {
            if (span.Page is not null && offset >= span.CharStart && offset < span.CharEnd)
            {
                return span.Page;
            }
        }

        return null;
    }

    private static int? Read(IDictionary<string, object> metadata, string key)
        => metadata.TryGetValue(key, out var value)
            && value is not null
            && int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            && number >= 0
                ? number
                : null;
}
