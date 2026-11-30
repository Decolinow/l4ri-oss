using Lari.AI.Core.Documents.Domain;

namespace Lari.AI.Documents;

/// <summary>
/// Source locations for parsed blocks: the character range of each block in the extracted text and the page spans over
/// that text. The text is the Markdown rendering of the non-image blocks (what <c>ParseAsync</c> returns), so the
/// offsets are valid for the string a host stores as the document content.
/// </summary>
internal static class DocumentLocations
{
    /// <summary>
    /// Returns the blocks with <see cref="Block.Location"/> set to their character range in the rendered text. A page
    /// already on a block's location is kept. Image blocks are not part of the text and get no location.
    /// </summary>
    public static IReadOnlyList<Block> Annotate(IReadOnlyList<Block> blocks)
    {
        var textBlocks = blocks.Where(block => block is not ImageBlock).ToList();
        ToMarkdownVisitor.VisitWithRanges(textBlocks, out var ranges);

        var located = new Dictionary<Block, Block>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < textBlocks.Count; index++)
        {
            var block = textBlocks[index];
            located[block] = block with
            {
                Location = new SourceSpan(block.Location?.Page, ranges[index].Start, ranges[index].End)
            };
        }

        return blocks.Select(block => located.TryGetValue(block, out var replacement) ? replacement : block).ToList();
    }

    /// <summary>
    /// Builds the <see cref="DocumentContent"/> of a parsed model: the Markdown text of its non-image blocks plus, when
    /// the blocks carry pages, the page spans over that text.
    /// </summary>
    public static DocumentContent ToContent(DocumentModel model)
    {
        var textBlocks = model.Blocks.Where(block => block is not ImageBlock).ToList();
        var text = ToMarkdownVisitor.VisitWithRanges(textBlocks, out var ranges);
        return new DocumentContent(text, model.Attachments, model.Metadata)
        {
            PageSpans = BuildPageSpans(textBlocks, ranges, text.Length)
        };
    }

    // Contiguous spans: each run of blocks on one page owns the text from its first block up to the next run, so the
    // line breaks between blocks and a chunk that starts at a blank line still map to a page.
    private static IReadOnlyList<SourceSpan>? BuildPageSpans(
        IReadOnlyList<Block> blocks,
        IReadOnlyList<(int Start, int End)> ranges,
        int textLength)
    {
        var runs = new List<(int Page, int Start)>();
        for (var index = 0; index < blocks.Count; index++)
        {
            if (blocks[index].Location?.Page is not { } page)
            {
                continue;
            }

            if (runs.Count == 0 || runs[^1].Page != page)
            {
                runs.Add((page, runs.Count == 0 ? 0 : ranges[index].Start));
            }
        }

        if (runs.Count == 0)
        {
            return null;
        }

        var spans = new List<SourceSpan>(runs.Count);
        for (var index = 0; index < runs.Count; index++)
        {
            var end = index + 1 < runs.Count ? runs[index + 1].Start : textLength;
            spans.Add(new SourceSpan(runs[index].Page, runs[index].Start, end));
        }

        return spans;
    }
}
