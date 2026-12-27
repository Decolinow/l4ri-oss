using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using System.Text;

namespace Lari.AI.Documents;

/// <summary>
/// Parser for plain text and Markdown. A <c>.md</c> or <c>.markdown</c> file is read as Markdown (headings of levels 1 to 3, fenced code, block quotes, lists, tables and paragraphs);
/// any other extension handled here (<c>.txt</c>) becomes one paragraph with the trimmed text. Stateless.
/// </summary>
public class TextParser : IDocumentParser
{
    /// <inheritdoc/>
    /// <remarks>True for <c>.txt</c>, <c>.md</c> and <c>.markdown</c>, compared case-insensitively like the other parsers.</remarks>
    public bool CanParse(string extension) =>
        extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) || IsMarkdownExtension(extension);

    private static bool IsMarkdownExtension(string? extension) =>
        extension is not null
        && (extension.Equals(".md", StringComparison.OrdinalIgnoreCase) || extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc/>
    /// <remarks>The text is the Markdown rendering of the blocks of <see cref="ParseStructuredAsync"/>.</remarks>
    public async Task<DocumentContent> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        var model = await ParseStructuredAsync(stream, fileName, cancellationToken);
        return DocumentLocations.ToContent(model);
    }

    /// <inheritdoc/>
    /// <remarks>The stream is read to the end as text (the encoding of its byte order mark, else strict UTF-8, else Windows-1252; <c>metadata["encoding"]</c> says which) and is left open: the caller owns it. The decision between Markdown and plain text is made on the extension of <paramref name="fileName"/>, compared case-insensitively.</remarks>
    public async Task<DocumentModel> ParseStructuredAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        var (text, encoding) = await TextDecoding.ReadAsync(stream, cancellationToken);

        var model = IsMarkdownExtension(Path.GetExtension(fileName))
            ? ParseMarkdown(text)
            : new DocumentModel([new ParagraphBlock(text.Trim())]);
        return model with
        {
            Blocks = DocumentLocations.Annotate(model.Blocks),
            Metadata = new Dictionary<string, object> { ["encoding"] = encoding }
        };
    }

    private static DocumentModel ParseMarkdown(string markdown)
    {
        var blocks = new List<Block>();
        var lines = markdown.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (string.IsNullOrWhiteSpace(line)) continue;

            if (TryParseHeading(line, blocks)) continue;

            if (TryParseCodeBlock(lines, ref i, blocks)) continue;

            if (TryParseBlockquote(lines, ref i, blocks)) continue;

            if (TryParseUnorderedList(lines, ref i, blocks)) continue;

            if (TryParseOrderedList(lines, ref i, blocks)) continue;

            if (TryParseTable(lines, ref i, blocks)) continue;

            ParseParagraph(lines, ref i, line, blocks);
        }

        return new DocumentModel(blocks, null, null);
    }

    private static bool TryParseHeading(string line, List<Block> blocks)
    {
        if (line.StartsWith("### "))
        {
            blocks.Add(new HeadingBlock(3, line[4..].Trim()));
            return true;
        }
        if (line.StartsWith("## "))
        {
            blocks.Add(new HeadingBlock(2, line[3..].Trim()));
            return true;
        }
        if (line.StartsWith("# "))
        {
            blocks.Add(new HeadingBlock(1, line[2..].Trim()));
            return true;
        }
        return false;
    }

    private static bool TryParseCodeBlock(string[] lines, ref int i, List<Block> blocks)
    {
        var line = lines[i].TrimEnd();
        if (!line.StartsWith("```")) return false;

        var lang = line[3..].Trim();
        var code = new StringBuilder();
        i++;
        while (i < lines.Length && !lines[i].TrimStart().StartsWith("```"))
        {
            code.AppendLf(lines[i]);
            i++;
        }
        blocks.Add(new CodeBlock(lang, code.ToString().TrimEnd()));
        return true;
    }

    private static bool TryParseBlockquote(string[] lines, ref int i, List<Block> blocks)
    {
        var line = lines[i].TrimEnd();
        if (!line.StartsWith("> ")) return false;

        var quoteText = new StringBuilder(line[2..]);
        i++;
        while (i < lines.Length)
        {
            var current = lines[i].TrimEnd();
            if (current.StartsWith("> "))
            {
                quoteText.Append('\n').Append(current[2..]);
                i++;
            }
            else break;
        }
        i--;
        blocks.Add(new QuoteBlock(quoteText.ToString().Trim()));
        return true;
    }

    private static bool TryParseUnorderedList(string[] lines, ref int i, List<Block> blocks)
    {
        var line = lines[i].TrimEnd();
        if (line.Length < 2) return false;
        if (line[0] is not ('-' or '*' or '+') || line[1] != ' ') return false;

        var items = new List<string>();
        while (i < lines.Length)
        {
            var current = lines[i].TrimEnd();
            if (current.Length >= 2 && (current[0] is '-' or '*' or '+') && current[1] == ' ')
            {
                items.Add(current[2..].Trim());
                i++;
            }
            else break;
        }
        i--;
        blocks.Add(new ListBlock(false, items));
        return true;
    }

    private static bool TryParseOrderedList(string[] lines, ref int i, List<Block> blocks)
    {
        var line = lines[i].TrimEnd();
        var match = System.Text.RegularExpressions.Regex.Match(line, @"^(\d+)\.\s(.*)");
        if (!match.Success) return false;

        var items = new List<string>();
        while (i < lines.Length)
        {
            var current = lines[i].TrimEnd();
            var m = System.Text.RegularExpressions.Regex.Match(current, @"^(\d+)\.\s(.*)");
            if (m.Success)
            {
                items.Add(m.Groups[2].Value.Trim());
                i++;
            }
            else break;
        }
        i--;
        blocks.Add(new ListBlock(true, items));
        return true;
    }

    private static bool TryParseTable(string[] lines, ref int i, List<Block> blocks)
    {
        var line = lines[i].TrimEnd();
        if (!line.StartsWith('|') || !line.EndsWith('|')) return false;

        var tableLines = new List<string>();
        while (i < lines.Length)
        {
            var current = lines[i].TrimEnd();
            if (current.StartsWith('|') && current.EndsWith('|'))
            {
                tableLines.Add(current);
                i++;
            }
            else break;
        }
        i--;

        if (tableLines.Count < 2) return false;

        var headers = ParseTableRow(tableLines[0]);
        var dataRows = new List<IReadOnlyList<string>>();
        for (int r = 2; r < tableLines.Count; r++)
        {
            dataRows.Add(ParseTableRow(tableLines[r]));
        }
        blocks.Add(new TableBlock(headers, dataRows));
        return true;
    }

    private static void ParseParagraph(string[] lines, ref int i, string firstLine, List<Block> blocks)
    {
        var paraLines = new List<string> { firstLine };
        i++;
        while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
        {
            paraLines.Add(lines[i].TrimEnd());
            i++;
        }
        i--;
        blocks.Add(new ParagraphBlock(string.Join('\n', paraLines).Trim()));
    }

    private static List<string> ParseTableRow(string row)
    {
        return row.Trim('|').Split('|')
            .Select(c => c.Trim().Replace("\\|", "|"))
            .ToList();
    }
}
