using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Core.Memory.Graph;

namespace Lari.AI.Runtime.Memory.Graph.Extraction;

/// <summary>
/// Canonical keys, ids and the conservative resolution of entities of one user. Same type and same folded name are one entity; an
/// alias is merged only when the memory itself states it in one quote or writes two well-known spellings of one thing; anything
/// else (a first name against a full name, another abbreviation, a near spelling) is not merged and at most produces a hint.
/// Never across users, never across types.
/// </summary>
public static class EntityResolver
{
    private static readonly string[] AliasMarkers =
    [
        @"aka", @"a\.k\.a\.", @"also known as", @"also called", @"(?:tamb[eé]m|tbm) conhecid[oa] como", @"(?:tamb[eé]m|tbm) chamad[oa] de", @"conhecid[oa] como"
    ];

    // Unambiguous spellings of one thing, the preferred one first.
    private static readonly string[][] KnownSpellings =
    [
        ["PostgreSQL", "Postgres"],
        ["MongoDB", "Mongo"],
        ["Kubernetes", "K8s"],
        ["JavaScript", "JS"],
        ["TypeScript", "TS"],
        ["New York", "NYC"]
    ];

    /// <summary>
    /// Which name to keep when a memory writes one thing in two well-known spellings: the preferred spelling as written, with the
    /// other one as its alias. A memory that writes only one of them keeps <paramref name="name"/> and no alias.
    /// </summary>
    public static (string Name, string? Alias) PreferredSpelling(string content, string name)
    {
        var group = Array.Find(KnownSpellings, spellings => spellings.Contains(name, StringComparer.OrdinalIgnoreCase));
        if (group is null)
        {
            return (name, null);
        }

        var written = group
            .Select(spelling => Regex.Match(
                content, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(spelling)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .Where(match => match.Success)
            .Select(match => match.Value)
            .ToArray();
        return written.Length < 2 ? (name, null) : (written[0], written[1]);
    }

    /// <summary>
    /// Builds the key that identifies an entity within a memory: the type, a colon and the folded name.
    /// </summary>
    public static string CanonicalKey(string type, string name) => type + ":" + TextFolding.Fold(name);

    /// <summary>A stable id: <c>ent_</c> and the first 20 characters of the base32 SHA-256 of tenant, user and key.</summary>
    public static string EntityId(string tenantId, string userId, string canonicalKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId}\u001f{userId}\u001f{canonicalKey}"));
        return "ent_" + Base32(hash)[..20];
    }

    /// <summary>
    /// Builds the stable id of a relation from the memory, the two endpoints, the type and the polarity.
    /// </summary>
    public static string RelationId(string memoryId, string sourceId, string type, string targetId, RelationPolarity polarity)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{memoryId}\u001f{sourceId}\u001f{type}\u001f{targetId}\u001f{polarity}"));
        return "rel_" + Base32(hash)[..20];
    }

    /// <summary>
    /// Whether the memory text states that <paramref name="a"/> and <paramref name="b"/> name the same thing, in the form
    /// <c>A (B)</c> or <c>A aka B</c> (also in Portuguese). Both names must appear in the text as written.
    /// </summary>
    public static bool StatesAlias(string content, string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        var left = Regex.Escape(a.Trim());
        var right = Regex.Escape(b.Trim());
        foreach (var (first, second) in new[] { (left, right), (right, left) })
        {
            if (Regex.IsMatch(content, $@"{first}\s*\(\s*{second}\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return true;
            }

            foreach (var marker in AliasMarkers)
            {
                if (Regex.IsMatch(
                        content, $@"{first}\s*,?\s*\(?\s*{marker}\s+{second}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The similarity score of two entities of the same type that are not the same entity but might be: one folded name is a
    /// token prefix of the other, or their normalised distance is at most 0.15. <see langword="null"/> when they are unrelated or
    /// the same. Only used for a dotted hint, never to merge.
    /// </summary>
    public static double? PossiblySameScore(string canonicalKeyA, string canonicalKeyB)
    {
        var (typeA, nameA) = Split(canonicalKeyA);
        var (typeB, nameB) = Split(canonicalKeyB);
        if (typeA != typeB || nameA == nameB || nameA.Length == 0 || nameB.Length == 0)
        {
            return null;
        }

        var tokensA = nameA.Split(' ');
        var tokensB = nameB.Split(' ');
        var (shorter, longer) = tokensA.Length <= tokensB.Length ? (tokensA, tokensB) : (tokensB, tokensA);
        if (shorter.Length < longer.Length && shorter.SequenceEqual(longer.Take(shorter.Length)))
        {
            return 0.8;
        }

        var distance = TextFolding.NormalisedDistance(nameA, nameB);
        return distance <= 0.15 ? Math.Round(1 - distance, 2) : null;
    }

    private static (string Type, string Name) Split(string canonicalKey)
    {
        var index = canonicalKey.IndexOf(':');
        return index < 0 ? (string.Empty, canonicalKey) : (canonicalKey[..index], canonicalKey[(index + 1)..]);
    }

    private static string Base32(byte[] data)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        var result = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                result.Append(alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            result.Append(alphabet[(buffer << (5 - bits)) & 31]);
        }

        return result.ToString();
    }
}
