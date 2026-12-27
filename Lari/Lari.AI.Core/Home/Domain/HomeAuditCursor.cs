using System.Globalization;

namespace Lari.AI.Core.Home.Domain;

/// <summary>The position after which the next page of the home audit starts, ordered by instant and then id, both descending.</summary>
/// <param name="Ticks">The UTC ticks of the last record returned.</param>
/// <param name="Id">The id of the last record returned, as 32 hexadecimal digits.</param>
public sealed record HomeAuditCursor(long Ticks, string Id)
{
    /// <summary>The most records one page returns.</summary>
    public const int MaxPageSize = 500;

    /// <summary>The cursor of a token; <c>null</c> for no token.</summary>
    /// <exception cref="ArgumentException">The token was not made by <see cref="ToString"/>.</exception>
    public static HomeAuditCursor? Parse(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var parts = token.Split('.');
        if (parts.Length != 2
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || !Guid.TryParseExact(parts[1], "N", out var id))
        {
            throw new ArgumentException("The cursor is not valid.", nameof(token));
        }

        return new HomeAuditCursor(ticks, id.ToString("N"));
    }

    /// <summary>The token of the cursor.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Ticks}.{Id}");
}
