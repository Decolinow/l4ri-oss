using Lari.AI.Core.Documents.Domain;
using System.Text;

namespace Lari.AI.Documents;

/// <summary>Renders the blocks of a <see cref="DocumentModel"/> as Markdown text.</summary>
public static class ToMarkdownVisitor
{
    /// <summary>
    /// Renders the model as Markdown: headings as <c>#</c> lines, paragraphs followed by a blank line, tables, lists, fenced code blocks (with their language),
    /// quotes with a <c>&gt;</c> prefix, and images as <c>data:</c> URI images. A block of another type writes nothing. A model with no blocks gives an empty string.
    /// </summary>
    /// <param name="model">The document to render.</param>
    /// <returns>The Markdown text.</returns>
    public static string Visit(DocumentModel model)
        => VisitWithRanges(model.Blocks, out _);

    /// <summary>
    /// Renders the blocks like <see cref="Visit"/> and reports, for each block, the character range it occupies in the
    /// returned text (start inclusive, end exclusive, without the line breaks that follow the block).
    /// </summary>
    internal static string VisitWithRanges(IReadOnlyList<Block> blocks, out IReadOnlyList<(int Start, int End)> ranges)
    {
        var list = new List<(int Start, int End)>(blocks.Count);
        ranges = list;
        if (blocks.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        foreach (var block in blocks)
        {
            var start = sb.Length;
            VisitBlock(block, sb);
            var end = sb.Length;
            while (end > start && sb[end - 1] is '\r' or '\n')
            {
                end--;
            }

            list.Add((start, end));
        }

        return sb.ToString();
    }

    private static void VisitBlock(Block block, StringBuilder sb)
    {
        switch (block)
        {
            case HeadingBlock h:
                sb.Append('#', h.Level);
                sb.Append(' ');
                sb.AppendLf(h.Text);
                break;

            case ParagraphBlock p:
                sb.AppendLf(p.Text);
                sb.AppendLf();
                break;

            case TableBlock t:
                RenderTable(t, sb);
                break;

            case ListBlock l:
                RenderList(l, sb);
                break;

            case CodeBlock c:
                sb.AppendLf("```" + c.Language);
                sb.AppendLf(c.Code);
                sb.AppendLf("```");
                break;

            case QuoteBlock q:
                sb.Append("> ");
                sb.AppendLf(q.Text);
                break;

            case ImageBlock img:
                sb.AppendLf($"![{img.Name}](data:{img.ContentType};base64,{img.DataBase64})");
                break;
        }
    }

    private static void RenderTable(TableBlock table, StringBuilder sb)
    {
        sb.Append("| ");
        sb.Append(string.Join(" | ", table.Headers));
        sb.AppendLf(" |");

        sb.Append("| ");
        sb.Append(string.Join(" | ", table.Headers.Select(_ => "---")));
        sb.AppendLf(" |");

        foreach (var row in table.Rows)
        {
            sb.Append("| ");
            sb.Append(string.Join(" | ", row));
            sb.AppendLf(" |");
        }

        sb.AppendLf();
    }

    private static void RenderList(ListBlock list, StringBuilder sb)
    {
        MarkdownLists.Append(list, sb);
        sb.AppendLf();
    }
}
