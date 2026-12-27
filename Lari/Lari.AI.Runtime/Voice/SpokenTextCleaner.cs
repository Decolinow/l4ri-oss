using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Voice;

/// <summary>
/// Turns a markdown reply into the words to say: code, tables and images become a short notice, links keep only their label, and
/// identifiers and key-like strings are left out.
/// </summary>
public static partial class SpokenTextCleaner
{
    /// <summary>The text to speak, one paragraph, list item or heading per line; empty when there is nothing to say.</summary>
    /// <param name="markdown">The reply.</param>
    /// <param name="language">The BCP 47 tag the notices are said in: Portuguese for <c>pt</c> or none, English otherwise.</param>
    public static string Clean(string? markdown, string? language = null)
    {
        var portuguese = language is null || language.StartsWith("pt", StringComparison.OrdinalIgnoreCase);
        var code = portuguese ? "Tem um bloco de código na tela." : "There is a code block on the screen.";
        var table = portuguese ? "Tem uma tabela na tela." : "There is a table on the screen.";
        var image = portuguese ? "Tem uma imagem na tela." : "There is an image on the screen.";
        var link = portuguese ? "o link na tela" : "the link on the screen";

        var lines = new List<string>();
        var paragraph = new StringBuilder();
        string? fence = null;
        var inTable = false;

        void Flush()
        {
            if (paragraph.Length == 0)
                return;
            lines.Add(paragraph.ToString());
            paragraph.Clear();
        }

        void Notice(string notice)
        {
            Flush();
            if (lines.Count == 0 || lines[^1] != notice)
                lines.Add(notice);
        }

        var source = HtmlComment().Replace(markdown ?? string.Empty, " ").Replace("\r", string.Empty);
        foreach (var raw in source.Split('\n'))
        {
            var line = raw.Trim();
            if (fence is not null)
            {
                if (line.StartsWith(fence, StringComparison.Ordinal))
                    fence = null;
                continue;
            }

            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                fence = line[..3];
                Notice(code);
                continue;
            }

            if (line.StartsWith('|'))
            {
                if (!inTable)
                    Notice(table);
                inTable = true;
                continue;
            }

            inTable = false;
            if (line.Length == 0 || Rule().IsMatch(line))
            {
                Flush();
                continue;
            }

            if (Image().IsMatch(line))
            {
                line = Image().Replace(line, string.Empty).Trim();
                Notice(image);
            }

            var block = BlockMarker().Match(line);
            if (block.Success)
            {
                Flush();
                line = line[block.Length..];
            }

            line = Link().Replace(line, "$1");
            line = Url().Replace(line, match => link + match.Groups["tail"].Value);
            line = HtmlTag().Replace(line, " ");
            line = Identifier().Replace(line, string.Empty);
            line = Emphasis().Replace(line, string.Empty);
            line = EmptyBrackets().Replace(line, string.Empty);
            line = Spaces().Replace(line, " ");
            line = SpaceBeforeMark().Replace(line, "$1").Trim();
            if (line.Length == 0)
                continue;

            if (paragraph.Length > 0)
                paragraph.Append(' ');
            paragraph.Append(line);
            if (block.Success)
                Flush();
        }

        Flush();
        return string.Join('\n', lines);
    }

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"^([-*_])(\s*\1){2,}$")]
    private static partial Regex Rule();

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)")]
    private static partial Regex Image();

    [GeneratedRegex(@"^(#{1,6}\s+|>\s*|[-*+]\s+(\[[ xX]\]\s+)?|\d{1,3}[.)]\s+)+")]
    private static partial Regex BlockMarker();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"<?\b(https?://|www\.)[^\s<>]*?(?<tail>[.,;:!?)]*)>?(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"</?[a-zA-Z][^>]*>")]
    private static partial Regex HtmlTag();

    // GUIDs and long strings mixing letters and digits (ids, hashes, keys).
    [GeneratedRegex(@"(?<![\w-])([0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}|(?=[A-Za-z0-9_\-+/=]*\d)(?=[A-Za-z0-9_\-+/=]*[A-Za-z])[A-Za-z0-9_\-+/=]{20,})(?![\w-])")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\*+|~~|`|(?<!\w)_+|_+(?!\w)")]
    private static partial Regex Emphasis();

    [GeneratedRegex(@"\(\s*\)|\[\s*\]")]
    private static partial Regex EmptyBrackets();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\s+([.,;:!?])")]
    private static partial Regex SpaceBeforeMark();
}
