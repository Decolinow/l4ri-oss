using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Core.Identity.Domain;

/// <summary>Limits of the access profile model (section 3.2 of the design).</summary>
public static class AccessProfileLimits
{
    /// <summary>Shortest profile name, in characters.</summary>
    public const int NameMinLength = 2;
    /// <summary>Longest profile name, in characters.</summary>
    public const int NameMaxLength = 60;
    /// <summary>Longest profile description, in characters.</summary>
    public const int DescriptionMaxLength = 280;
    /// <summary>Most lines in a profile description.</summary>
    public const int DescriptionMaxLines = 4;
    /// <summary>Most permissions one profile can hold.</summary>
    public const int MaxPermissionsPerProfile = 200;
    /// <summary>Shortest permission id, in characters.</summary>
    public const int PermissionIdMinLength = 3;
    /// <summary>Longest permission id, in characters.</summary>
    public const int PermissionIdMaxLength = 100;

    /// <summary>Custom profiles per tenant.</summary>
    public const int MaxProfilesPerTenant = 100;

    /// <summary>Profiles one user can hold in a tenant.</summary>
    public const int MaxProfilesPerUser = 10;

    /// <summary>Largest request body of the access profile routes, in bytes.</summary>
    public const int MaxRequestBodyBytes = 32 * 1024;
}

/// <summary>Validation and normalization of the text and ids of an access profile. No I/O.</summary>
public static partial class AccessProfileRules
{
    /// <summary>Prefix of the id of a custom profile.</summary>
    public const string CustomIdPrefix = "apf_";

    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    [GeneratedRegex("^[a-z0-9][a-z0-9._:-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PermissionIdPattern();

    [GeneratedRegex("^apf_[a-z2-7]{26}$", RegexOptions.CultureInvariant)]
    private static partial Regex CustomIdPattern();

    /// <summary>A new custom profile id: <c>apf_</c> plus a base32 of a version 7 GUID (26 lower-case characters).</summary>
    public static string NewCustomId()
    {
        Span<byte> bytes = stackalloc byte[16];
        Guid.CreateVersion7().TryWriteBytes(bytes, bigEndian: true, out _);
        var builder = new StringBuilder(CustomIdPrefix, CustomIdPrefix.Length + 26);
        // 128 bits as 26 groups of 5 bits (the last group is padded with zero bits).
        var buffer = 0;
        var bits = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                builder.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }

            buffer &= (1 << bits) - 1;
        }

        if (bits > 0)
        {
            builder.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return builder.ToString();
    }

    /// <summary>True for the shape of a custom profile id (<c>apf_</c> plus 26 base32 characters).</summary>
    public static bool IsCustomId(string? id) => id is not null && CustomIdPattern().IsMatch(id);

    /// <summary>Trim and lower-case an id as the stores and memberships keep it.</summary>
    public static string NormalizeId(string? id) => (id ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// Validates and normalizes a name: trims, applies NFKC, collapses runs of white space, refuses control and format characters,
    /// and requires 2 to 60 characters. Returns the stable error code (<c>invalid_name</c>) otherwise.
    /// </summary>
    public static bool TryNormalizeName(string? name, out string normalized, out string? errorCode)
    {
        normalized = string.Empty;
        errorCode = "invalid_name";
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string composed;
        try
        {
            composed = name.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return false;
        }

        var builder = new StringBuilder(composed.Length);
        var previousWasSpace = false;
        foreach (var rune in composed.EnumerateRunes())
        {
            if (IsForbidden(rune))
            {
                return false;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                if (!previousWasSpace)
                {
                    builder.Append(' ');
                }

                previousWasSpace = true;
                continue;
            }

            previousWasSpace = false;
            builder.Append(rune.ToString());
        }

        var result = builder.ToString().Trim();
        if (result.EnumerateRunes().Count() is < AccessProfileLimits.NameMinLength or > AccessProfileLimits.NameMaxLength)
        {
            return false;
        }

        normalized = result;
        errorCode = null;
        return true;
    }

    /// <summary>
    /// The comparison form of a normalized name, a pragmatic Unicode "skeleton": NFKC (width and compatibility forms), the capital i, the
    /// vertical bar and their Cyrillic and Greek twins read as a lower-case L, lower case, diacritics removed, "i" read as "l" too, the Latin look-alikes of
    /// Cyrillic, Greek, Armenian and small-capital letters folded to the Latin letter, the digits zero and one read as "o" and "l", and
    /// "rn" and "vv" read as "m" and "w". Two names whose skeletons are equal collide, so a name that only imitates another (the Cyrillic
    /// "а" for the Latin "a", "Adm1nistrator", "Adrnin") cannot be created next to it. This is deliberately not the whole UTS #39 table.
    /// </summary>
    public static string NameKey(string normalizedName)
    {
        var composed = (normalizedName ?? string.Empty).Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(composed.Length);
        foreach (var character in composed)
        {
            builder.Append(CapitalIAndBar.Contains(character) ? 'l' : char.ToLowerInvariant(character));
        }

        var stripped = new StringBuilder(builder.Length);
        foreach (var character in builder.ToString().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            stripped.Append(Confusables.TryGetValue(character, out var latin) ? latin : character);
        }

        // Lower case again (a dotted capital I only shows after the marks are gone), then i and l read alike, and the two-letter imitations.
        return stripped.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant()
            .Replace('i', 'l')
            .Replace("rn", "m", StringComparison.Ordinal)
            .Replace("vv", "w", StringComparison.Ordinal);
    }

    /// <summary>Validates and normalizes a description: at most 280 characters and 4 lines, no control or format characters except line breaks.</summary>
    public static bool TryNormalizeDescription(string? description, out string normalized, out string? errorCode)
    {
        normalized = string.Empty;
        errorCode = null;
        if (string.IsNullOrWhiteSpace(description))
        {
            return true;
        }

        string composed;
        try
        {
            composed = description.Normalize(NormalizationForm.FormKC).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        }
        catch (ArgumentException)
        {
            errorCode = "invalid_description";
            return false;
        }

        var lines = 1;
        foreach (var rune in composed.EnumerateRunes())
        {
            if (rune.Value == '\n')
            {
                lines++;
                continue;
            }

            if (IsForbidden(rune))
            {
                errorCode = "invalid_description";
                return false;
            }
        }

        if (lines > AccessProfileLimits.DescriptionMaxLines
            || composed.EnumerateRunes().Count() > AccessProfileLimits.DescriptionMaxLength)
        {
            errorCode = "invalid_description";
            return false;
        }

        normalized = composed;
        return true;
    }

    /// <summary>True when the id has the shape of a permission id (3 to 100 characters, <c>^[a-z0-9][a-z0-9._:-]*$</c>).</summary>
    public static bool IsValidPermissionId(string? permission)
        => permission is { Length: >= AccessProfileLimits.PermissionIdMinLength and <= AccessProfileLimits.PermissionIdMaxLength }
            && PermissionIdPattern().IsMatch(permission);

    /// <summary>Trims, lower-cases, drops blanks and duplicates, and orders ordinally.</summary>
    public static IReadOnlyList<string> NormalizePermissions(IEnumerable<string>? permissions)
        => (permissions ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static bool IsForbidden(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        if (Rune.IsWhiteSpace(rune) && category == UnicodeCategory.SpaceSeparator)
        {
            return false;
        }

        return category is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.Surrogate
            or UnicodeCategory.PrivateUse
            or UnicodeCategory.OtherNotAssigned
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator;
    }

    // Capital i, vertical bar and the capital Cyrillic and Greek i: read as a lower-case L before the case is folded.
    private static readonly HashSet<char> CapitalIAndBar = ['I', '|', '\u0406', '\u0399', '\u04C0', '\u2160'];

    // Characters (already lower case, without diacritics) that look like a Latin letter or digit, folded to it. Not a full confusables
    // table: it covers Cyrillic, Greek, Armenian and the Latin small capitals and variants, which are the practical imitations.
    private static readonly Dictionary<char, char> Confusables = BuildConfusables();

    private static Dictionary<char, char> BuildConfusables()
    {
        var map = new Dictionary<char, char>();

        // Cyrillic.
        Add(map, 'a', "\u0430");
        Add(map, 'b', "\u0432\u044C\u0183");
        Add(map, 'c', "\u0441\u03F2\u1D04");
        Add(map, 'd', "\u0501\u1D05");
        Add(map, 'e', "\u0435\u0451\u04BD\u1D07");
        Add(map, 'h', "\u043D\u04BB\u0570\u029C");
        Add(map, 'i', "\u0456\u0131\u0269\u026A\u03B9\u0131");
        Add(map, 'j', "\u0458\u03F3\u1D0A");
        Add(map, 'k', "\u043A\u03BA\u1D0B");
        Add(map, 'l', "\u04CF\u0269\u029F\u2113\u0049\u0031\u007C");
        Add(map, 'm', "\u043C\u1D0D");
        Add(map, 'n', "\u03B7\u0578\u0272\u0274");
        Add(map, 'o', "\u043E\u03BF\u0585\u1D0F\u0030");
        Add(map, 'p', "\u0440\u03C1\u1D18");
        Add(map, 'q', "\u051B");
        Add(map, 'r', "\u0433\u0280");
        Add(map, 's', "\u0455\uA731");
        Add(map, 't', "\u0442\u03C4\u1D1B");
        Add(map, 'u', "\u03C5\u03BC\u057D\u1D1C");
        Add(map, 'v', "\u03BD\u0475\u1D20");
        Add(map, 'w', "\u0461\u051D\u03C9\u1D21");
        Add(map, 'x', "\u0445\u03C7");
        Add(map, 'y', "\u0443\u03B3\u028F");
        Add(map, 'z', "\u1D22");
        Add(map, 'g', "\u0261\u0262");
        Add(map, 'a', "\u03B1\u0251\u1D00");
        Add(map, 'b', "\u03B2\u0299");
        Add(map, 'e', "\u03B5");
        return map;

        static void Add(Dictionary<char, char> target, char latin, string lookalikes)
        {
            foreach (var character in lookalikes)
            {
                target.TryAdd(character, latin);
            }
        }
    }
}
