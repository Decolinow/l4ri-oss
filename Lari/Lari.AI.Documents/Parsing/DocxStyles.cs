using DocumentFormat.OpenXml.Packaging;
using System.Text.RegularExpressions;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Lari.AI.Documents;

/// <summary>
/// The paragraph styles of a Word package, resolved through their <c>basedOn</c> chain. The style id is not a reliable
/// name: Word localises the built-in ids in some languages and users create their own, so a heading is recognised by the
/// style name ("heading 2") or by the outline level the style carries, not only by an id that starts with "Heading".
/// </summary>
internal sealed partial class DocxStyles
{
    private const int MaxChainDepth = 12;

    private readonly Dictionary<string, StyleInfo> _styles;

    private DocxStyles(Dictionary<string, StyleInfo> styles) => _styles = styles;

    public static DocxStyles Load(MainDocumentPart main)
    {
        var styles = new Dictionary<string, StyleInfo>(StringComparer.Ordinal);
        if (main.StyleDefinitionsPart?.Styles is { } root)
        {
            foreach (var style in root.Elements<W.Style>())
            {
                if (style.StyleId?.Value is not { Length: > 0 } id) continue;

                var outline = style.StyleParagraphProperties?.OutlineLevel?.Val?.Value;
                var numbering = style.StyleParagraphProperties?.NumberingProperties;
                styles[id] = new StyleInfo(
                    style.StyleName?.Val?.Value,
                    style.BasedOn?.Val?.Value,
                    outline,
                    numbering?.NumberingId?.Val?.Value,
                    numbering?.NumberingLevelReference?.Val?.Value);
            }
        }

        return new DocxStyles(styles);
    }

    /// <summary>
    /// The heading level (1 to 6) of a paragraph, or <c>null</c> when it is body text. A style id that starts with
    /// "Heading" keeps its historical meaning; otherwise the style name, the outline level of the style chain, and an
    /// outline level set on the paragraph itself decide.
    /// </summary>
    public int? ResolveHeadingLevel(W.Paragraph paragraph)
    {
        var properties = paragraph.ParagraphProperties;
        var styleId = properties?.ParagraphStyleId?.Val?.Value;
        if (styleId is not null && styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase))
        {
            var number = styleId["Heading".Length..];
            return int.TryParse(number, out var parsed) ? Math.Clamp(parsed, 1, 6) : 1;
        }

        if (properties?.OutlineLevel?.Val?.Value is { } direct)
        {
            return OutlineToLevel(direct);
        }

        var current = styleId;
        for (var depth = 0; depth < MaxChainDepth && current is not null && _styles.TryGetValue(current, out var style); depth++)
        {
            if (style.Name is not null && HeadingName().Match(style.Name) is { Success: true } match)
            {
                return Math.Clamp(int.Parse(match.Groups["n"].Value), 1, 6);
            }

            if (style.OutlineLevel is { } outline)
            {
                return OutlineToLevel(outline);
            }

            current = style.BasedOn;
        }

        return null;
    }

    /// <summary>
    /// The numbering a paragraph style applies (the built-in "List Bullet" and "List Number" styles carry it on the style,
    /// not on the paragraph), found through the <c>basedOn</c> chain.
    /// </summary>
    public (int? NumId, int? Level) ResolveNumbering(string? styleId)
    {
        int? level = null;
        var current = styleId;
        for (var depth = 0; depth < MaxChainDepth && current is not null && _styles.TryGetValue(current, out var style); depth++)
        {
            level ??= style.NumberingLevel;
            if (style.NumberingId is { } numId)
            {
                return (numId, level);
            }

            current = style.BasedOn;
        }

        return (null, level);
    }

    // Outline levels 0 to 8 are heading levels 1 to 9; 9 means body text.
    private static int? OutlineToLevel(int outline)
        => outline is >= 0 and <= 8 ? Math.Clamp(outline + 1, 1, 6) : null;

    [GeneratedRegex(@"^\s*heading\s*(?<n>[1-9])\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingName();

    private sealed record StyleInfo(string? Name, string? BasedOn, int? OutlineLevel, int? NumberingId, int? NumberingLevel);
}
