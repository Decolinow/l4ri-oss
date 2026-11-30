using System.Globalization;

namespace Lari.AI.Core.BackgroundActions.Domain;

/// <summary>
/// A tenant-scoped listing of background actions, newest first (requested time, then id, both descending). Every filter that is set
/// must hold. <see cref="Cursor"/> continues a previous page; <see cref="Offset"/> skips items for screens that page by number.
/// </summary>
/// <param name="TenantId">The tenant whose actions are listed; required.</param>
public sealed record BackgroundActionQuery(string TenantId)
{
    /// <summary>The largest page size; <see cref="EffectiveLimit"/> clamps to it.</summary>
    public const int MaxLimit = 200;

    /// <summary>Only actions of this user.</summary>
    public string? UserId { get; init; }
    /// <summary>Only actions of this agent.</summary>
    public Guid? AgentId { get; init; }
    /// <summary>Only actions requested by this run.</summary>
    public Guid? RunId { get; init; }
    /// <summary>Only actions of this chat session.</summary>
    public string? SessionId { get; init; }
    /// <summary>Only actions of this tool; see <see cref="ToolNameFilter"/> for how the name is matched.</summary>
    public string? ToolName { get; init; }

    /// <summary>
    /// The tool name every store filters on: trimmed, and <c>null</c> when blank. A store matches it case-insensitively and in full, so
    /// the three stores agree on what a name with stray spaces selects.
    /// </summary>
    public string? ToolNameFilter => string.IsNullOrWhiteSpace(ToolName) ? null : ToolName.Trim();

    /// <summary>Only actions in one of these states; null or empty does not filter.</summary>
    public IReadOnlyList<BackgroundActionStatus>? Statuses { get; init; }

    /// <summary>Only actions requested at or after this time.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>The cursor of the last item of the previous page (see <see cref="BackgroundActionCursor"/>); an invalid one is ignored.</summary>
    public string? Cursor { get; init; }
    /// <summary>Items to skip, for screens that page by number. Prefer <see cref="Cursor"/> for stable paging.</summary>
    public int Offset { get; init; }
    /// <summary>The page size asked for; the default is 25.</summary>
    public int Limit { get; init; } = 25;

    /// <summary><see cref="Limit"/> clamped to 1 through <see cref="MaxLimit"/>.</summary>
    public int EffectiveLimit => Math.Clamp(Limit, 1, MaxLimit);
}

/// <summary>The keyset position after the last item of a page: opaque to callers, the same in every store.</summary>
public static class BackgroundActionCursor
{
    /// <summary>Encodes the position after <paramref name="last"/> as a URL-safe token: its request time in ticks and its id.</summary>
    public static string Encode(BackgroundAction last)
        => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            last.RequestedAt.UtcTicks.ToString(CultureInfo.InvariantCulture) + "|" + last.Id)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Reads a token made by <see cref="Encode"/>; <see langword="false"/> for a blank, oversized or malformed one.</summary>
    public static bool TryDecode(string? cursor, out DateTimeOffset requestedAt, out string id)
    {
        requestedAt = default;
        id = string.Empty;
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 200)
        {
            return false;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            var text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            var bar = text.IndexOf('|');
            if (bar <= 0 || !long.TryParse(text.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks > DateTime.MaxValue.Ticks)
            {
                return false;
            }

            requestedAt = new DateTimeOffset(ticks, TimeSpan.Zero);
            id = text[(bar + 1)..];
            return id.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>True when <paramref name="candidate"/> sorts strictly after the cursor position in the newest-first order.</summary>
    public static bool IsAfter(BackgroundAction candidate, DateTimeOffset cursorRequestedAt, string cursorId)
        => candidate.RequestedAt < cursorRequestedAt
            || (candidate.RequestedAt == cursorRequestedAt && string.CompareOrdinal(candidate.Id, cursorId) < 0);
}
