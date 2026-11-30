using System.Security.Cryptography;

namespace Lari.AI.Core.BackgroundActions.Domain;

/// <summary>
/// The id of a background action: <c>bga_</c> and 128 random bits in base64url (22 characters). It is unguessable and not
/// sequential, so knowing one id says nothing about another; access is still checked against the tenant, user and agent.
/// </summary>
public static class BackgroundActionId
{
    /// <summary>Prefix of every id.</summary>
    public const string Prefix = "bga_";
    private const int Length = 4 + 22;

    /// <summary>Creates a new id.</summary>
    public static string New()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Prefix + Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>True when <paramref name="value"/> has the shape of an id this class produces. A malformed id is never looked up.</summary>
    public static bool IsWellFormed(string? value)
    {
        if (value is null || value.Length != Length || !value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var c in value.AsSpan(Prefix.Length))
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
