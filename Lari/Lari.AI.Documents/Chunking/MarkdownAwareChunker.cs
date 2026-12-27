using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using System.Text;

namespace Lari.AI.Documents.Chunking;

/// <summary>
/// Structure-aware chunker for Markdown and plain text, stateless and safe to share. Text is split into paragraphs at blank lines and
/// ATX heading lines (<c>#</c> to <c>######</c>) become headings; blocks are then packed into chunks of at most the token budget
/// (the estimate is one token per four characters, rounded up, at least one). A new heading starts a new chunk, so a chunk never
/// spans two sections; tables, lists, code blocks and images are kept whole as one chunk each and can exceed the budget; an
/// oversized paragraph is split at line breaks or whitespace. Each chunk carries <c>sectionPath</c> (headings joined with <c>" &gt; "</c>),
/// <c>blockTypes</c> and, when known, the character range (and page range) it covers in the source.
/// </summary>
public class MarkdownAwareChunker : ITextChunker
{
    /// <inheritdoc/>
    /// <remarks>The work is synchronous: the returned task is already completed. Overlap is applied after chunking by <c>ChunkingTextUtilities.ApplyOverlap</c>.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTokensPerChunk"/> is below 1, or <paramref name="overlapTokens"/> is negative or not smaller than <paramref name="maxTokensPerChunk"/>.</exception>
    public Task<IEnumerable<TextChunk>> ChunkAsync(
        string text,
        int maxTokensPerChunk,
        int overlapTokens = 0,
        CancellationToken cancellationToken = default)
    {
        // Paragraphs are separated by a blank line ("\n\n"). Each keeps the character range it has in the input, so a
        // chunk can report where it came from (charStart / charEnd).
        // Headings ("# Title" lines, as the extractors render them) become heading blocks so the chunks record sectionPath.
        var blocks = SplitParagraphs(text)
            .SelectMany(paragraph => ToBlocks(paragraph.Text, paragraph.Start))
            .ToList();
        var document = new DocumentModel(blocks);
        return Task.FromResult<IEnumerable<TextChunk>>(
            ChunkDocument(document, maxTokensPerChunk, overlapTokens));
    }

    /// <summary>
    /// Turns one paragraph of the input into blocks: the ATX heading lines (<c>#</c> to <c>######</c> followed by a space) at its
    /// start become <see cref="HeadingBlock"/>s and the rest stays one <see cref="ParagraphBlock"/>. Extracted Markdown puts a
    /// heading on the line right before its text, so the heading and the first paragraph arrive in one blank-line-separated
    /// segment. A segment that opens a code fence is left alone. Every block keeps its range in the input.
    /// </summary>
    private static IEnumerable<Block> ToBlocks(string paragraph, int offset)
    {
        var position = 0;
        if (!paragraph.StartsWith("```", StringComparison.Ordinal))
        {
            while (position < paragraph.Length)
            {
                var lineEnd = paragraph.IndexOf('\n', position);
                var next = lineEnd < 0 ? paragraph.Length : lineEnd + 1;
                var line = paragraph[position..(lineEnd < 0 ? paragraph.Length : lineEnd)].TrimEnd();
                if (!TryParseHeading(line, out var level, out var title))
                {
                    break;
                }

                yield return new HeadingBlock(level, title)
                {
                    Location = new SourceSpan(null, offset + position, offset + position + line.Length)
                };
                position = next;
            }
        }

        var rest = paragraph[position..].TrimEnd();
        if (rest.Length > 0)
        {
            yield return new ParagraphBlock(rest)
            {
                Location = new SourceSpan(null, offset + position, offset + position + rest.Length)
            };
        }
    }

    private static bool TryParseHeading(string line, out int level, out string title)
    {
        level = 0;
        title = string.Empty;
        while (level < line.Length && line[level] == '#')
        {
            level++;
        }

        if (level is < 1 or > 6 || level >= line.Length || line[level] is not (' ' or '\t'))
        {
            return false;
        }

        title = line[level..].Trim();
        return title.Length > 0;
    }

    /// <summary>
    /// Splits on a blank line (two line breaks in a row, each LF or CRLF, so "\n\n" and "\r\n\r\n" alike), with trimmed,
    /// non-empty entries, and reports the trimmed range of each paragraph in <paramref name="text"/> (the range is in the
    /// text as given, CR characters included).
    /// </summary>
    private static IEnumerable<(string Text, int Start, int End)> SplitParagraphs(string text)
    {
        var position = 0;
        while (true)
        {
            // A blank line inside a code fence does not end the paragraph: the code stays whole, and a "# comment" line of it
            // is never read as a heading.
            var searchFrom = position;
            int separator;
            int separatorLength;
            while (true)
            {
                separator = FindBlankLine(text, searchFrom, out separatorLength);
                if (separator < 0 || !HasOpenFence(text, position, separator))
                {
                    break;
                }

                searchFrom = separator + separatorLength;
            }

            var segmentEnd = separator < 0 ? text.Length : separator;
            var start = position;
            while (start < segmentEnd && char.IsWhiteSpace(text[start])) start++;
            var end = segmentEnd;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            if (end > start)
            {
                yield return (text[start..end], start, end);
            }

            if (separator < 0)
            {
                yield break;
            }

            position = separator + separatorLength;
        }
    }

    /// <summary>Whether the lines of <c>text[start..end]</c> open a code fence (a line starting with three backticks or tildes) that they do not close.</summary>
    private static bool HasOpenFence(string text, int start, int end)
    {
        var open = false;
        var position = start;
        while (position < end)
        {
            var lineEnd = text.IndexOf('\n', position, end - position);
            if (lineEnd < 0)
            {
                lineEnd = end;
            }

            var line = text.AsSpan(position, lineEnd - position).TrimStart();
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                open = !open;
            }

            position = lineEnd + 1;
        }

        return open;
    }

    /// <summary>
    /// Finds the next blank line at or after <paramref name="from"/>: a line break (LF or CRLF) directly followed by
    /// another. Returns the index where the first line break starts and the length of both, or -1 when there is none.
    /// </summary>
    private static int FindBlankLine(string text, int from, out int length)
    {
        var search = from;
        while (search < text.Length)
        {
            var lf = text.IndexOf('\n', search);
            if (lf < 0)
            {
                break;
            }

            var start = lf > from && text[lf - 1] == '\r' ? lf - 1 : lf;
            var next = lf + 1;
            if (next < text.Length && text[next] == '\n')
            {
                length = next + 1 - start;
                return start;
            }

            if (next + 1 < text.Length && text[next] == '\r' && text[next + 1] == '\n')
            {
                length = next + 2 - start;
                return start;
            }

            search = next;
        }

        length = 0;
        return -1;
    }

    /// <summary>Chunks an already parsed document with the rules described on the type; the blocks of the model are the input instead of text.</summary>
    /// <param name="document">The parsed document whose blocks are chunked.</param>
    /// <param name="maxTokensPerChunk">Token budget of a chunk (estimated as one token per four characters).</param>
    /// <param name="overlapTokens">Tokens repeated from the end of the previous chunk; 0 for none.</param>
    /// <returns>The chunks in document order.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTokensPerChunk"/> is below 1, or <paramref name="overlapTokens"/> is negative or not smaller than <paramref name="maxTokensPerChunk"/>.</exception>
    public IReadOnlyList<TextChunk> ChunkDocument(
        DocumentModel document,
        int maxTokensPerChunk,
        int overlapTokens = 0)
    {
        if (maxTokensPerChunk < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTokensPerChunk));
        }

        if (overlapTokens < 0 || overlapTokens >= maxTokensPerChunk)
        {
            throw new ArgumentOutOfRangeException(nameof(overlapTokens));
        }

        // With overlap, text is packed up to the budget minus the overlap, so the tokens carried over from the previous chunk
        // still fit in the budget; packed to the full budget, a chunk had no room and the overlap was silently dropped. The room
        // kept for it is at most a quarter of the budget, so an overlap close to the budget does not shrink the chunks to a few words.
        var packBudget = maxTokensPerChunk - Math.Min(overlapTokens, maxTokensPerChunk / 4);
        var chunks = new List<TextChunk>();
        var headingStack = new List<string>();
        var headingLevels = new List<int>();
        var currentChunkText = new StringBuilder();
        var currentChunkTokens = 0;
        var currentBlockTypes = new List<string>();
        var currentLocation = new LocationTracker();

        foreach (var block in document.Blocks)
        {
            var blockText = FormatBlock(block);
            var blockTokens = EstimateTokens(blockText);
            var blockType = GetBlockType(block);

            if (block is HeadingBlock && currentBlockTypes.Any(type => type != "heading"))
            {
                // A new section starts a new chunk, so a chunk never mixes two sections and its sectionPath is the one of its text.
                FlushCurrentChunk();
            }

            UpdateHeadingStack(headingStack, headingLevels, block);

            if (block is TableBlock or ListBlock or CodeBlock or ImageBlock)
            {
                FlushCurrentChunk();
                var metadata = BuildMetadata(headingStack, new[] { blockType }, LocationTracker.Of(block));
                // These structures are kept atomic so tables, lists and code
                // blocks do not lose their internal relationships. A single
                // atomic block may therefore exceed the nominal paragraph
                // budget; callers can inspect its metadata and choose a
                // structure-aware strategy if they need stricter limits.
                chunks.Add(new TextChunk(blockText, blockTokens, metadata));
                continue;
            }

            if (blockTokens > packBudget)
            {
                FlushCurrentChunk();
                // A table cut into parts keeps its header row and separator at the top of every part, so a row is never read
                // without its column names. The budget leaves room for them.
                var tableHeader = block is ParagraphBlock ? TryReadTableHeader(blockText) : null;
                var headerTokens = tableHeader is null ? 0 : EstimateTokens(tableHeader) + 1;
                if (headerTokens >= packBudget / 2)
                {
                    tableHeader = null;
                    headerTokens = 0;
                }

                var partIndex = 0;
                foreach (var (part, offset) in SplitToTokenBudget(blockText, packBudget - headerTokens))
                {
                    // Every part has its own metadata and its own range. For a paragraph the formatted text is the source
                    // text, so the part's offset is exact; any other block reports the range of the whole block. The repeated
                    // header is not part of that range.
                    var partLocation = block is ParagraphBlock
                        ? LocationTracker.Of(block, offset, part.Length)
                        : LocationTracker.Of(block);
                    var partText = tableHeader is not null && partIndex > 0 ? tableHeader + "\n" + part : part;
                    partIndex++;
                    chunks.Add(new TextChunk(
                        partText,
                        EstimateTokens(partText),
                        BuildMetadata(headingStack, new[] { blockType }, partLocation)));
                }
                continue;
            }

            if (currentChunkTokens + blockTokens > packBudget && currentChunkTokens > 0)
            {
                FlushCurrentChunk();

            }

            if (currentChunkText.Length > 0)
            {
                currentChunkText.Append('\n');
                currentChunkTokens += 1;
            }

            currentChunkText.Append(blockText);
            currentChunkTokens += blockTokens;
            currentBlockTypes.Add(blockType);
            currentLocation.Add(block);
        }

        FlushCurrentChunk();
        return ChunkingTextUtilities.ApplyOverlap(
            chunks,
            maxTokensPerChunk,
            overlapTokens);

        void FlushCurrentChunk()
        {
            if (currentChunkText.Length > 0)
            {
                var metadata = BuildMetadata(headingStack, currentBlockTypes, currentLocation);
                chunks.Add(new TextChunk(currentChunkText.ToString(), currentChunkTokens, metadata));
                currentChunkText.Clear();
                currentChunkTokens = 0;
                currentBlockTypes.Clear();
                currentLocation = new LocationTracker();
            }
        }
    }

    private static string FormatBlock(Block block) => block switch
    {
        HeadingBlock h => new string('#', h.Level) + " " + h.Text,
        ParagraphBlock p => p.Text,
        TableBlock t => FormatTable(t),
        ListBlock l => FormatList(l),
        CodeBlock c => "```" + c.Language + "\n" + c.Code + "\n```",
        ImageBlock i => "![image](" + i.Name + " - " + i.ContentType + ")",
        QuoteBlock q => "> " + q.Text.Replace("\n", "\n> "),
        _ => string.Empty
    };

    private static string FormatTable(TableBlock table)
    {
        var sb = new StringBuilder();
        sb.Append("| ").AppendJoin(" | ", table.Headers).AppendLf(" |");
        sb.Append("| ").AppendJoin(" | ", table.Headers.Select(_ => "---")).AppendLf(" |");
        foreach (var row in table.Rows)
        {
            sb.Append("| ").AppendJoin(" | ", row).AppendLf(" |");
        }
        return sb.ToString();
    }

    private static string FormatList(ListBlock list)
    {
        var sb = new StringBuilder();
        MarkdownLists.Append(list, sb);
        return sb.ToString();
    }

    private static void UpdateHeadingStack(List<string> stack, List<int> levels, Block block)
    {
        if (block is not HeadingBlock heading) return;

        // A heading closes every open heading of the same or a deeper level, by level and not by depth: a document
        // that starts at level 2 keeps its level-2 sections as siblings instead of nesting each under the one before.
        while (levels.Count > 0 && levels[^1] >= heading.Level)
        {
            levels.RemoveAt(levels.Count - 1);
            stack.RemoveAt(stack.Count - 1);
        }

        levels.Add(heading.Level);
        stack.Add(heading.Text);
    }

    private static string GetBlockType(Block block) => block switch
    {
        HeadingBlock => "heading",
        ParagraphBlock => "paragraph",
        TableBlock => "table",
        ListBlock => "list",
        CodeBlock => "code",
        ImageBlock => "image",
        QuoteBlock => "quote",
        _ => "unknown"
    };

    /// <summary>
    /// Collects the source location of the blocks that make up one chunk: the first and last page and the smallest range
    /// of characters that covers them. Blocks without a location (built by hand) add nothing.
    /// </summary>
    private sealed class LocationTracker
    {
        private int? _pageStart;
        private int? _pageEnd;
        private int? _charStart;
        private int? _charEnd;

        public static LocationTracker Of(Block block, int? offset = null, int? length = null)
        {
            var tracker = new LocationTracker();
            tracker.Add(block, offset, length);
            return tracker;
        }

        public void Add(Block block, int? offset = null, int? length = null)
        {
            if (block.Location is not { } location)
            {
                return;
            }

            if (location.Page is { } page)
            {
                _pageStart = _pageStart is null ? page : Math.Min(_pageStart.Value, page);
                _pageEnd = _pageEnd is null ? page : Math.Max(_pageEnd.Value, page);
            }

            var start = location.CharStart + (offset ?? 0);
            var end = length is { } size ? start + size : location.CharEnd;
            _charStart = _charStart is null ? start : Math.Min(_charStart.Value, start);
            _charEnd = _charEnd is null ? end : Math.Max(_charEnd.Value, end);
        }

        public void WriteTo(Dictionary<string, object> metadata)
        {
            if (_pageStart is { } pageStart && _pageEnd is { } pageEnd)
            {
                metadata[RagMetadataKeys.PageStart] = pageStart;
                metadata[RagMetadataKeys.PageEnd] = pageEnd;
            }

            if (_charStart is { } charStart && _charEnd is { } charEnd)
            {
                metadata[RagMetadataKeys.CharStart] = charStart;
                metadata[RagMetadataKeys.CharEnd] = charEnd;
            }
        }
    }

    private static Dictionary<string, object> BuildMetadata(
        List<string> headingStack,
        IReadOnlyList<string> blockTypes,
        LocationTracker location)
    {
        var metadata = new Dictionary<string, object>();
        if (headingStack.Count > 0)
        {
            metadata["sectionPath"] = string.Join(" > ", headingStack);
        }
        if (blockTypes.Count > 0)
        {
            metadata["blockTypes"] = blockTypes.Distinct().ToList();
        }
        location.WriteTo(metadata);
        return metadata;
    }

    /// <summary>
    /// The header row and the separator row of a Markdown table that starts the text (<c>| a | b |</c> then <c>| --- | --- |</c>),
    /// or <see langword="null"/> when the text does not start with one.
    /// </summary>
    private static string? TryReadTableHeader(string text)
    {
        var first = text.IndexOf('\n');
        if (first < 0)
        {
            return null;
        }

        var second = text.IndexOf('\n', first + 1);
        var separator = (second < 0 ? text[(first + 1)..] : text[(first + 1)..second]).Trim();
        var header = text[..first].TrimEnd();
        if (!header.StartsWith('|') || separator.Length < 3 || !separator.StartsWith('|'))
        {
            return null;
        }

        foreach (var character in separator)
        {
            if (character is not ('|' or '-' or ':' or ' '))
            {
                return null;
            }
        }

        return separator.Contains("---", StringComparison.Ordinal) ? header + "\n" + separator : null;
    }

    private static int EstimateTokens(string text)
        => Math.Max(1, (int)Math.Ceiling(text.Length / 4.0));

    private static IReadOnlyList<(string Text, int Offset)> SplitToTokenBudget(
        string text,
        int maxTokensPerChunk)
    {
        var maxCharacters = Math.Max(1, maxTokensPerChunk * 4);
        if (text.Length <= maxCharacters)
        {
            return [(text, 0)];
        }

        var parts = new List<(string Text, int Offset)>();
        var offset = 0;
        while (offset < text.Length)
        {
            var length = Math.Min(maxCharacters, text.Length - offset);
            if (offset + length < text.Length)
            {
                // Prefer the last line break in the second half of the window, so the rows of a table and the items of a
                // list (one per line) are not cut in the middle; without one, the last whitespace.
                var boundary = text.LastIndexOf('\n', offset + length - 1, length);
                if (boundary < offset + length / 2)
                {
                    boundary = offset + length - 1;
                    while (boundary > offset
                        && !char.IsWhiteSpace(text[boundary]))
                    {
                        boundary--;
                    }
                }

                if (boundary > offset)
                {
                    length = boundary - offset;
                }
                else if (length > 1
                    && char.IsHighSurrogate(text[offset + length - 1])
                    && char.IsLowSurrogate(text[offset + length]))
                {
                    // No whitespace to break at: never cut between the two halves of a surrogate pair.
                    length--;
                }
            }

            var raw = text.Substring(offset, length);
            var part = raw.Trim();
            if (part.Length > 0)
            {
                // Offset of the trimmed part in the block text, so a part can report its own character range.
                parts.Add((part, offset + (raw.Length - raw.TrimStart().Length)));
            }

            offset += Math.Max(1, length);
            while (offset < text.Length && char.IsWhiteSpace(text[offset]))
            {
                offset++;
            }
        }

        return parts;
    }
}
