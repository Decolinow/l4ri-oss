using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Meta's limits for interactive messages, checked before the Graph API is called. Each check returns the reason a message
/// would be refused, or <c>null</c>. Lengths are counted in UTF-16 units, so a text with emoji is refused slightly early.
/// </summary>
public static class WhatsAppInteractiveLimits
{
    /// <summary>Reply buttons per message.</summary>
    public const int MaxButtons = 3;

    /// <summary>Characters of a reply button title, of a list button and of a link button.</summary>
    public const int MaxButtonTitle = 20;

    /// <summary>Characters of a reply button id.</summary>
    public const int MaxButtonId = 256;

    /// <summary>Characters of the body of a reply-button or link-button message.</summary>
    public const int MaxBody = 1024;

    /// <summary>Characters of the body of a list message.</summary>
    public const int MaxListBody = 4096;

    /// <summary>Rows of a list.</summary>
    public const int MaxListRows = 10;

    /// <summary>Characters of a list row title and of a section title.</summary>
    public const int MaxRowTitle = 24;

    /// <summary>Characters of a list row id.</summary>
    public const int MaxRowId = 200;

    /// <summary>Characters of a list row description.</summary>
    public const int MaxRowDescription = 72;

    /// <summary>Checks a reply-button message.</summary>
    public static string? CheckButtons(string bodyText, IReadOnlyCollection<ChannelInteractiveButton>? buttons)
    {
        if (CheckBody(bodyText) is { } body)
        {
            return body;
        }

        if (buttons is null || buttons.Count is < 1 or > MaxButtons)
        {
            return $"Interactive messages require 1 to {MaxButtons} buttons.";
        }

        foreach (var button in buttons)
        {
            var problem = Check("button id", button.Id, MaxButtonId) ?? Check("button title", button.Title, MaxButtonTitle);
            if (problem is not null)
            {
                return problem;
            }
        }

        if (buttons.Select(b => b.Id).Distinct(StringComparer.Ordinal).Count() != buttons.Count)
        {
            return "Interactive button ids must be unique.";
        }

        return buttons.Select(b => b.Title).Distinct(StringComparer.Ordinal).Count() == buttons.Count
            ? null
            : "Interactive button titles must be unique.";
    }

    /// <summary>Checks a list message.</summary>
    public static string? CheckList(string bodyText, ChannelInteractiveList list)
    {
        ArgumentNullException.ThrowIfNull(list);

        if ((Check("body text", bodyText, MaxListBody) ?? Check("list button text", list.ButtonText, MaxButtonTitle)) is { } head)
        {
            return head;
        }

        if (list.Rows is null || list.Rows.Count is < 1 or > MaxListRows)
        {
            return $"Interactive lists require 1 to {MaxListRows} rows.";
        }

        if (list.SectionTitle is { Length: > MaxRowTitle })
        {
            return $"The list section title is longer than {MaxRowTitle} characters.";
        }

        foreach (var row in list.Rows)
        {
            var problem = Check("list row id", row.Id, MaxRowId) ?? Check("list row title", row.Title, MaxRowTitle);
            if (problem is not null)
            {
                return problem;
            }

            if (row.Description is { Length: > MaxRowDescription })
            {
                return $"A list row description is longer than {MaxRowDescription} characters.";
            }
        }

        return list.Rows.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() == list.Rows.Count
            ? null
            : "List row ids must be unique.";
    }

    /// <summary>Checks a link-button message.</summary>
    public static string? CheckLink(string bodyText, ChannelInteractiveLink link)
    {
        ArgumentNullException.ThrowIfNull(link);

        if ((CheckBody(bodyText) ?? Check("link button text", link.Title, MaxButtonTitle)) is { } head)
        {
            return head;
        }

        return Uri.TryCreate(link.Url, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
            ? null
            : "The link button requires an absolute http or https URL.";
    }

    private static string? CheckBody(string? bodyText) => Check("body text", bodyText, MaxBody);

    private static string? Check(string name, string? value, int max)
        => string.IsNullOrWhiteSpace(value) ? $"The interactive {name} is required."
            : value.Length > max ? $"The interactive {name} is longer than {max} characters."
            : null;
}
