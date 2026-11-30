using System.Globalization;
using System.Text;

namespace Lari.AI.Runtime.Tools.Reflection;

/// <summary>
/// Turns any text into a function name every provider accepts: <c>^[a-zA-Z0-9_-]{1,64}$</c>. A single name that does not
/// match makes the provider reject the whole request, so names derived from agent or server names go through here.
/// </summary>
internal static class ToolFunctionName
{
    private const int DisambiguatorLength = 8;

    /// <summary>
    /// Folds accents (<c>Atenção</c> becomes <c>atencao</c>), lower-cases, turns every other character that is not an ASCII
    /// letter, digit, <c>_</c> or <c>-</c> into <c>_</c>, collapses runs of <c>_</c>, trims them and cuts to
    /// <paramref name="maxLength"/>. Nothing usable gives <c>tool</c>.
    /// </summary>
    public static string Normalize(string raw, int maxLength = 64)
    {
        var builder = new StringBuilder(raw.Length);
        foreach (var character in (raw ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var lower = char.ToLowerInvariant(character);
            var keep = lower is >= 'a' and <= 'z' or >= '0' and <= '9' or '-';
            var next = keep ? lower : '_';
            if (next == '_' && builder.Length > 0 && builder[^1] == '_')
            {
                continue;
            }

            builder.Append(next);
        }

        var name = builder.ToString().Trim('_');
        if (name.Length > maxLength)
        {
            name = name[..maxLength].TrimEnd('_');
        }

        return name.Length == 0 ? "tool" : name;
    }

    /// <summary>
    /// Returns <paramref name="name"/> when it is free, otherwise the name with <c>_</c> and the first characters of
    /// <paramref name="disambiguator"/> appended (the base is cut so the total stays within 64). The result is added to
    /// <paramref name="used"/> and is never a name that was already in it.
    /// </summary>
    public static string MakeUnique(string name, ISet<string> used, string disambiguator)
    {
        if (used.Add(name))
        {
            return name;
        }

        var tag = Normalize(disambiguator, DisambiguatorLength);
        for (var attempt = 0; ; attempt++)
        {
            var suffix = attempt == 0 ? $"_{tag}" : $"_{tag}_{attempt}";
            var candidate = (name.Length + suffix.Length > 64 ? name[..(64 - suffix.Length)] : name) + suffix;
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
