using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Turns an HTML page into the text a reader sees: the title, the body without scripts, styles and markup, and the links as
/// <c>text (url)</c>. A bounded regex pass, not a parser: it is meant for what a model reads, not for rendering.
/// </summary>
public static partial class HtmlTextExtractor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    /// <summary>True when <paramref name="mediaType"/> or the start of <paramref name="body"/> says the body is HTML.</summary>
    public static bool LooksLikeHtml(string? mediaType, string body)
    {
        if (mediaType is not null
            && (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
                || mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (mediaType is not null && !mediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var head = body.AsSpan(0, Math.Min(body.Length, 512)).TrimStart();
        return head.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Extracts the readable text of <paramref name="html"/>.</summary>
    public static string Extract(string html)
    {
        try
        {
            var title = TitleRegex().Match(html) is { Success: true } match ? Collapse(Decode(StripTags(match.Groups[1].Value))) : string.Empty;
            var text = CommentRegex().Replace(html, " ");
            text = NonContentRegex().Replace(text, " ");
            text = LinkRegex().Replace(text, link =>
            {
                var label = Collapse(Decode(StripTags(link.Groups[2].Value)));
                var target = WebUtility.HtmlDecode(link.Groups[1].Value).Trim();
                var useful = target.Length > 0 && !target.StartsWith('#')
                    && !target.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase);
                return useful && label.Length > 0 ? $"{label} ({target})" : label;
            });
            text = BlockRegex().Replace(text, "\n");
            text = Decode(StripTags(text));

            var lines = text.Split('\n').Select(Collapse).Where(line => line.Length > 0);
            var body = string.Join('\n', lines);
            return title.Length > 0 ? $"Title: {title}\n\n{body}" : body;
        }
        catch (RegexMatchTimeoutException)
        {
            return StripTagsFallback(html);
        }
    }

    private static string StripTags(string html) => TagRegex().Replace(html, " ");

    private static string StripTagsFallback(string html)
    {
        var builder = new StringBuilder(html.Length);
        var inTag = false;
        foreach (var character in html)
        {
            if (character == '<') { inTag = true; builder.Append(' '); }
            else if (character == '>') { inTag = false; }
            else if (!inTag) { builder.Append(character); }
        }

        return WebUtility.HtmlDecode(builder.ToString()).Trim();
    }

    private static string Decode(string text) => WebUtility.HtmlDecode(text);

    private static string Collapse(string line) => SpacesRegex().Replace(line, " ").Trim();

    [GeneratedRegex(@"<title[^>]*>(.*?)</title\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CommentRegex();

    [GeneratedRegex(@"<(script|style|noscript|template|svg|head|iframe|object)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex NonContentRegex();

    [GeneratedRegex("""<a\b[^>]*?\bhref\s*=\s*["']([^"']*)["'][^>]*>(.*?)</a\s*>""", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"</?(p|div|br|li|ul|ol|tr|table|section|article|header|footer|nav|main|aside|h[1-6]|pre|blockquote|hr|form)\b[^>]*>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex BlockRegex();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"[ \t\r\f\v ]+", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SpacesRegex();
}
