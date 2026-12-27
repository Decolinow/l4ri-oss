using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Paging;

/// <summary>
/// The opaque token a list endpoint hands out to continue a keyset page: the <c>(timestamp, id)</c> of the last row of the page,
/// as URL-safe text. A client passes it back unchanged and never builds or reads one; a token that does not decode is refused.
/// </summary>
public static class KeysetCursorToken
{
    private const string Version = "k1";

    /// <summary>The longest token the endpoints accept, so a request cannot make them decode a large value.</summary>
    public const int MaxLength = 128;

    /// <summary>Encodes the position of <paramref name="timestamp"/> and <paramref name="id"/> as a token.</summary>
    /// <param name="timestamp">The timestamp of the last row of the page.</param>
    /// <param name="id">The id of the last row of the page.</param>
    public static string Encode(DateTimeOffset timestamp, Guid id)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{Version}.{timestamp.UtcTicks}.{id:N}");
        return Base64Url.EncodeToString(Encoding.ASCII.GetBytes(text));
    }

    /// <summary>Decodes <paramref name="token"/>; returns <c>false</c> (and no cursor) when it is blank, too long or not a token this class made.</summary>
    /// <param name="token">The token from the request.</param>
    /// <param name="cursor">The position the token names.</param>
    public static bool TryDecode(string? token, out UsagePageCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxLength)
        {
            return false;
        }

        try
        {
            var text = Encoding.ASCII.GetString(Base64Url.DecodeFromChars(token));
            var parts = text.Split('.');
            if (parts.Length != 3
                || parts[0] != Version
                || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
                || !Guid.TryParseExact(parts[2], "N", out var id))
            {
                return false;
            }

            cursor = new UsagePageCursor(new DateTimeOffset(ticks, TimeSpan.Zero), id);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
