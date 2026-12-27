using System.Text.RegularExpressions;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>A phone shows Markdown links as typed and cannot open a console path, so each link becomes text a person can use.</summary>
public static partial class WhatsAppLinks
{
    /// <summary>
    /// Rewrites <c>[label](target)</c>: an http(s) target follows the label; a console path follows it only when
    /// <paramref name="consoleBaseUrl"/> is an address a phone can open, and is otherwise named as a place in the console menu.
    /// No <c>](/</c> is left in the result.
    /// </summary>
    public static string ForPhone(string text, string? consoleBaseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var console = PublicAddress(consoleBaseUrl);
        var written = Link().Replace(text, match =>
        {
            var label = match.Groups["label"].Value;
            var target = match.Groups["target"].Value;
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return label == target ? target : $"{label}: {target}";
            }

            // Only a console path is replaced: any other target stays in sight, as an approval prompt may quote it.
            if (!target.StartsWith('/'))
            {
                return $"{label}: {target}";
            }

            return console is not null ? $"{label}: {console}{target}" : $"{label} {MenuPlace}";
        });

        // A link the pattern above cannot read (unclosed, or with brackets in the label) still loses its path.
        return Leftover().Replace(written, match => console is null ? $"] {MenuPlace}" : $"] {console}{match.Groups["path"].Value}");
    }

    private const string MenuPlace = "(no menu do console)";

    // A loopback or relative address means nothing on a phone.
    private static string? PublicAddress(string? address)
        => Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && !uri.IsLoopback
                ? address!.Trim().TrimEnd('/')
                : null;

    [GeneratedRegex(@"!?\[(?<label>(?:[^\[\]\r\n]|\[[^\[\]\r\n]*\])+)\]\(\s*<?(?<target>[^\s)<>]+)>?(?:\s+""[^""\r\n]*"")?\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"\]\(\s*<?(?<path>/[^\s)>]*)[^)\r\n]*\)?", RegexOptions.CultureInvariant)]
    private static partial Regex Leftover();
}
