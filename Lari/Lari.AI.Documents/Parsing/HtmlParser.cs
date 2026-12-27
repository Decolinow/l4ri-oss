using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Documents;

/// <summary>
/// Parser for HTML pages (<c>.html</c> and <c>.htm</c>). It keeps what a reader sees and drops the rest: scripts, styles,
/// navigation, footers, asides, embedded graphics, comments and hidden elements (the <c>hidden</c> attribute or an inline
/// <c>display:none</c> / <c>visibility:hidden</c>) are removed, character references are decoded
/// (<c>a&amp;ccedil;&amp;atilde;o</c> becomes the word it spells), and headings, paragraphs, lists, tables, preformatted code and block
/// quotes become the blocks of the document model, so the Markdown rendering carries the section titles the chunker turns
/// into a section path. The title of the page goes to <c>metadata["title"]</c>. Stateless; the markup is read leniently, so a
/// page with unclosed tags still yields its text.
/// </summary>
public partial class HtmlParser : IDocumentParser
{
    private static readonly HashSet<string> Suppressed = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "svg", "iframe", "object", "canvas", "head", "nav", "footer", "aside"
    };

    private static readonly HashSet<string> RawText = new(StringComparer.OrdinalIgnoreCase) { "script", "style" };

    private static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"
    };

    // Pages that hide these until a script runs would otherwise give no text at all.
    private static readonly HashSet<string> NeverHidden = new(StringComparer.OrdinalIgnoreCase) { "html", "body", "main" };

    [GeneratedRegex("""(?<name>[^\s=/"'>]+)(\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s>]+)))?""")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"(^|;)\s*(display\s*:\s*none|visibility\s*:\s*hidden)\s*(!\s*important\s*)?(;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenStyle();

    private static bool IsHidden(string attributes)
        => Attribute().Matches(attributes).Any(attribute =>
        {
            var name = attribute.Groups["name"].Value;
            var value = attribute.Groups["value"].Value;
            return (name.Equals("hidden", StringComparison.OrdinalIgnoreCase) && !value.Equals("until-found", StringComparison.OrdinalIgnoreCase))
                || (name.Equals("style", StringComparison.OrdinalIgnoreCase) && HiddenStyle().IsMatch(value));
        });

    private static readonly HashSet<string> Breaking = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "section", "article", "main", "header", "address", "figure", "figcaption", "dl", "dt", "dd", "hr", "details", "summary", "form", "fieldset"
    };

    /// <inheritdoc/>
    /// <remarks>True for <c>.html</c> and <c>.htm</c>, compared case-insensitively.</remarks>
    public bool CanParse(string extension) =>
        extension.Equals(".html", StringComparison.OrdinalIgnoreCase) || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc/>
    /// <remarks>The text is the Markdown rendering of the blocks of <see cref="ParseStructuredAsync"/>.</remarks>
    public async Task<DocumentContent> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        var model = await ParseStructuredAsync(stream, fileName, cancellationToken);
        return DocumentLocations.ToContent(model);
    }

    /// <inheritdoc/>
    /// <remarks>The stream is read to the end (UTF-8, or Windows-1252 when the bytes are not UTF-8; <c>metadata["encoding"]</c> says which) and is left open.</remarks>
    public async Task<DocumentModel> ParseStructuredAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        var (html, encoding) = await TextDecoding.ReadAsync(stream, cancellationToken);
        var model = ParseHtml(html);
        var metadata = new Dictionary<string, object>(model.Metadata ?? new Dictionary<string, object>()) { ["encoding"] = encoding };
        return model with { Blocks = DocumentLocations.Annotate(model.Blocks), Metadata = metadata };
    }

    /// <summary>Parses markup that is already decoded into blocks and the page title.</summary>
    internal static DocumentModel ParseHtml(string html)
    {
        var builder = new BlockBuilder();
        var position = 0;
        while (position < html.Length)
        {
            var open = html.IndexOf('<', position);
            if (open < 0)
            {
                builder.Text(html[position..]);
                break;
            }

            if (open > position)
            {
                builder.Text(html[position..open]);
            }

            if (string.CompareOrdinal(html, open, "<!--", 0, 4) == 0)
            {
                var close = html.IndexOf("-->", open + 4, StringComparison.Ordinal);
                position = close < 0 ? html.Length : close + 3;
                continue;
            }

            if (open + 1 < html.Length && (html[open + 1] == '!' || html[open + 1] == '?'))
            {
                var close = html.IndexOf('>', open);
                position = close < 0 ? html.Length : close + 1;
                continue;
            }

            var isEnd = open + 1 < html.Length && html[open + 1] == '/';
            var nameStart = open + (isEnd ? 2 : 1);
            var nameEnd = nameStart;
            while (nameEnd < html.Length && (char.IsLetterOrDigit(html[nameEnd]) || html[nameEnd] == '-' || html[nameEnd] == ':'))
            {
                nameEnd++;
            }

            if (nameEnd == nameStart)
            {
                // A lone '<' that does not start a tag is text.
                builder.Text("<");
                position = open + 1;
                continue;
            }

            var name = html[nameStart..nameEnd].ToLowerInvariant();
            var tagEnd = FindTagEnd(html, nameEnd);
            var selfClosing = tagEnd > 0 && html[tagEnd - 1] == '/';
            var attributes = html[nameEnd..Math.Min(tagEnd, html.Length)];
            position = Math.Min(tagEnd + 1, html.Length);

            if (!isEnd && RawText.Contains(name) && !selfClosing)
            {
                var closeTag = html.IndexOf("</" + name, position, StringComparison.OrdinalIgnoreCase);
                if (closeTag < 0)
                {
                    position = html.Length;
                }
                else
                {
                    var closeEnd = html.IndexOf('>', closeTag);
                    position = closeEnd < 0 ? html.Length : closeEnd + 1;
                }

                continue;
            }

            if (isEnd)
            {
                builder.EndTag(name);
            }
            else
            {
                builder.StartTag(name, attributes, selfClosing);
            }
        }

        return builder.Finish();
    }

    private static int FindTagEnd(string html, int from)
    {
        var quote = '\0';
        for (var index = from; index < html.Length; index++)
        {
            var current = html[index];
            if (quote != '\0')
            {
                if (current == quote)
                {
                    quote = '\0';
                }
            }
            else if (current is '"' or '\'')
            {
                quote = current;
            }
            else if (current == '>')
            {
                return index;
            }
        }

        return html.Length;
    }

    private sealed class BlockBuilder
    {
        private readonly List<Block> _blocks = [];
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _title = new();
        private readonly List<ListFrame> _lists = [];
        private readonly StringBuilder _pre = new();
        private string? _skipName;
        private int _skipDepth;
        private bool _inTitle;
        private bool _inPre;
        private string _preLanguage = string.Empty;
        private int _headingLevel;
        private int _quoteDepth;
        private StringBuilder? _item;
        private List<List<string>>? _tableRows;
        private List<string>? _row;
        private StringBuilder? _cell;
        private int _tableDepth;

        private StringBuilder Target => _cell ?? _item ?? _text;

        public void Text(string raw)
        {
            if (_inTitle)
            {
                _title.Append(WebUtility.HtmlDecode(raw));
                return;
            }

            if (_skipName is not null)
            {
                return;
            }

            var decoded = WebUtility.HtmlDecode(raw);
            if (_inPre)
            {
                _pre.Append(decoded.Replace(' ', ' '));
                return;
            }

            AppendCollapsed(Target, decoded);
        }

        public void StartTag(string name, string attributes, bool selfClosing)
        {
            if (name == "title")
            {
                _inTitle = !selfClosing;
                return;
            }

            if (_skipName is not null)
            {
                // A paragraph cannot hold a paragraph, so the next one closes a hidden one that has no end tag.
                if (name == "p" && _skipName == "p")
                {
                    _skipName = null;
                }
                else
                {
                    if (name == _skipName && !selfClosing)
                    {
                        _skipDepth++;
                    }

                    return;
                }
            }

            if (!Void.Contains(name) && !NeverHidden.Contains(name) && !selfClosing && IsHidden(attributes))
            {
                _skipName = name;
                _skipDepth = 1;
                return;
            }

            if (Suppressed.Contains(name))
            {
                if (!selfClosing)
                {
                    _skipName = name;
                    _skipDepth = 1;
                }

                return;
            }

            switch (name)
            {
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    Flush();
                    _headingLevel = name[1] - '0';
                    break;
                case "br":
                    if (_inPre)
                    {
                        _pre.Append('\n');
                    }
                    else
                    {
                        Target.Append('\n');
                    }

                    break;
                case "pre":
                    Flush();
                    _inPre = true;
                    _pre.Clear();
                    _preLanguage = string.Empty;
                    break;
                case "code" when _inPre:
                    _preLanguage = ReadLanguage(attributes);
                    break;
                case "blockquote":
                    Flush();
                    _quoteDepth++;
                    break;
                case "ul" or "ol":
                    StartList(ordered: name == "ol");
                    break;
                case "li":
                    CloseItem();
                    _item = new StringBuilder();
                    if (_lists.Count == 0)
                    {
                        _lists.Add(new ListFrame(false, [], OwnsBlock: true));
                    }

                    break;
                case "table":
                    if (_tableDepth++ == 0)
                    {
                        Flush();
                        _tableRows = [];
                    }

                    break;
                case "tr" when _tableRows is not null:
                    CloseRow();
                    _row = [];
                    break;
                case "td" or "th" when _tableRows is not null:
                    CloseCell();
                    _row ??= [];
                    _cell = new StringBuilder();
                    break;
                default:
                    if (Breaking.Contains(name))
                    {
                        Flush();
                    }

                    break;
            }
        }

        public void EndTag(string name)
        {
            if (name == "title")
            {
                _inTitle = false;
                return;
            }

            if (_skipName is not null)
            {
                if (name == _skipName && --_skipDepth == 0)
                {
                    _skipName = null;
                }

                return;
            }

            switch (name)
            {
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    var heading = Clean(_text.ToString());
                    _text.Clear();
                    if (heading.Length > 0 && _headingLevel > 0)
                    {
                        _blocks.Add(new HeadingBlock(_headingLevel, heading.Replace('\n', ' ')));
                    }

                    _headingLevel = 0;
                    break;
                case "pre":
                    var code = _pre.ToString().Trim('\r', '\n').TrimEnd();
                    _pre.Clear();
                    _inPre = false;
                    if (code.Length > 0)
                    {
                        _blocks.Add(new CodeBlock(_preLanguage, code));
                    }

                    break;
                case "blockquote":
                    Flush();
                    _quoteDepth = Math.Max(0, _quoteDepth - 1);
                    break;
                case "ul" or "ol":
                    EndList();
                    break;
                case "li":
                    CloseItem();
                    break;
                case "td" or "th":
                    CloseCell();
                    break;
                case "tr":
                    CloseRow();
                    break;
                case "table":
                    if (_tableDepth > 0 && --_tableDepth == 0)
                    {
                        EndTable();
                    }

                    break;
                default:
                    if (Breaking.Contains(name))
                    {
                        Flush();
                    }

                    break;
            }
        }

        public DocumentModel Finish()
        {
            while (_lists.Count > 0)
            {
                EndList();
            }

            if (_tableRows is not null)
            {
                EndTable();
            }

            Flush();
            Dictionary<string, object>? metadata = null;
            var title = Clean(_title.ToString());
            if (title.Length > 0)
            {
                metadata = new Dictionary<string, object> { ["title"] = title.Replace('\n', ' ') };
            }

            return new DocumentModel(_blocks, null, metadata);
        }

        // Ends the paragraph in progress. Inside a cell or a list item a block boundary is only a space.
        private void Flush()
        {
            if (_cell is not null || _item is not null)
            {
                var target = Target;
                if (target.Length > 0 && target[^1] != ' ' && target[^1] != '\n')
                {
                    target.Append(' ');
                }

                return;
            }

            var text = Clean(_text.ToString());
            _text.Clear();
            if (text.Length == 0)
            {
                return;
            }

            _blocks.Add(_quoteDepth > 0 ? new QuoteBlock(text) : new ParagraphBlock(text));
        }

        private void StartList(bool ordered)
        {
            if (_lists.Count == 0)
            {
                Flush();
                _lists.Add(new ListFrame(ordered, [], OwnsBlock: true));
                return;
            }

            // A nested list is flattened into the list that holds it, after the item it belongs to.
            CloseItem();
            _lists.Add(new ListFrame(ordered, _lists[^1].Items, OwnsBlock: false));
        }

        private void EndList()
        {
            if (_lists.Count == 0)
            {
                return;
            }

            CloseItem();
            var frame = _lists[^1];
            _lists.RemoveAt(_lists.Count - 1);
            if (frame.OwnsBlock && frame.Items.Count > 0)
            {
                _blocks.Add(new ListBlock(frame.Ordered, frame.Items));
            }
        }

        private void CloseItem()
        {
            if (_item is null)
            {
                return;
            }

            var text = Clean(_item.ToString());
            _item = null;
            if (text.Length > 0 && _lists.Count > 0)
            {
                _lists[^1].Items.Add(text.Replace('\n', ' '));
            }
        }

        private void CloseCell()
        {
            if (_cell is null)
            {
                return;
            }

            _row?.Add(Clean(_cell.ToString()).Replace('\n', ' '));
            _cell = null;
        }

        private void CloseRow()
        {
            CloseCell();
            if (_row is { Count: > 0 })
            {
                _tableRows?.Add(_row);
            }

            _row = null;
        }

        private void EndTable()
        {
            CloseRow();
            var rows = _tableRows ?? [];
            _tableRows = null;
            _tableDepth = 0;
            if (rows.Count == 0)
            {
                return;
            }

            var width = rows.Max(row => row.Count);
            IReadOnlyList<string> Pad(List<string> row) => [.. row, .. Enumerable.Repeat(string.Empty, width - row.Count)];
            _blocks.Add(new TableBlock(Pad(rows[0]), rows.Skip(1).Select(Pad).ToList()));
        }

        private static void AppendCollapsed(StringBuilder target, string text)
        {
            foreach (var character in text)
            {
                if (char.IsWhiteSpace(character) || character == ' ')
                {
                    if (target.Length > 0 && target[^1] != ' ' && target[^1] != '\n')
                    {
                        target.Append(' ');
                    }
                }
                else
                {
                    target.Append(character);
                }
            }
        }

        private static string Clean(string text)
        {
            var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0);
            return string.Join('\n', lines);
        }

        private static string ReadLanguage(string attributes)
        {
            var index = attributes.IndexOf("language-", StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return string.Empty;
            }

            var start = index + "language-".Length;
            var end = start;
            while (end < attributes.Length && (char.IsLetterOrDigit(attributes[end]) || attributes[end] is '-' or '+' or '#'))
            {
                end++;
            }

            return attributes[start..end];
        }
    }

    private sealed record ListFrame(bool Ordered, List<string> Items, bool OwnsBlock);
}
