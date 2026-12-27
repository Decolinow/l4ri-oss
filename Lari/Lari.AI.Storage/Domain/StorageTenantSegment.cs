using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Storage.Domain;

/// <summary>
/// Computes the folder name a tenant gets inside a provider: the tenant id itself when it is a safe, short
/// literal, otherwise <c>~</c> followed by 32 lower-case hex characters of the SHA-256 of the id. The id is
/// lower-cased first (the tenant stores compare ids without case), so one tenant never splits into two folders on a
/// case-sensitive file system and two spellings never share one on a case-insensitive one. A literal that Windows
/// reserves as a device name (<c>con</c>, <c>nul</c>, <c>com1</c>, with or without an extension) is hashed too, so the
/// local provider can store it. The <c>~</c> cannot appear in a literal segment, so a hashed segment never collides
/// with a literal one.
/// </summary>
public static partial class StorageTenantSegment
{
    [GeneratedRegex("^[A-Za-z0-9_-][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex LiteralPattern();

    /// <summary>
    /// Returns the folder name of the tenant: the lower-cased id when it is 1 to 64 letters, digits, <c>.</c>, <c>_</c> or <c>-</c> not starting with <c>.</c>, not ending with <c>.</c> and not a reserved device name, otherwise <c>~</c> and 32 hexadecimal characters of the SHA-256 of the lower-cased id. Throws when the id is blank.
    /// </summary>
    public static string For(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var folded = tenantId.ToLowerInvariant();
        if (LiteralPattern().IsMatch(folded) && !folded.EndsWith('.') && !IsReservedDeviceName(folded))
        {
            return folded;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(folded));
        return "~" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.Ordinal)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
        "conin$", "conout$"
    };

    private static bool IsReservedDeviceName(string folded)
    {
        var dot = folded.IndexOf('.');
        return ReservedDeviceNames.Contains(dot > 0 ? folded[..dot] : folded);
    }
}
