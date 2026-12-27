using System.Globalization;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.Application;

/// <summary>What a reply says.</summary>
public enum ChannelApprovalReplyKind
{
    /// <summary>Neither yes nor no.</summary>
    Unclear,
    /// <summary>Approve.</summary>
    Yes,
    /// <summary>Reject.</summary>
    No,
    /// <summary>A yes word or a code that was spoken: it never approves.</summary>
    SpokenYes
}

/// <summary>A read reply; <paramref name="ButtonPromptId"/> is the prompt a tapped button belongs to, null for typed text.</summary>
public sealed record ChannelApprovalReply(ChannelApprovalReplyKind Kind, Guid? ButtonPromptId = null);

/// <summary>Reads a reply. Typed text must be exactly a yes or no word: "sim, mas sem o lembrete" is not a yes.</summary>
public static class ChannelApprovalReplyParser
{
    private const string ApprovePrefix = "approve:";
    private const string RejectPrefix = "reject:";

    /// <summary>The id of the button that approves the prompt.</summary>
    public static string ApproveButtonId(Guid promptId) => ApprovePrefix + promptId.ToString("N");

    /// <summary>The id of the button that rejects the prompt.</summary>
    public static string RejectButtonId(Guid promptId) => RejectPrefix + promptId.ToString("N");

    /// <summary>The id of the button that shows where to see the prompt's call; it decides nothing.</summary>
    public static string DetailsButtonId(Guid promptId) => "det:" + promptId.ToString("N");

    /// <summary>The id of the button a message is a tap of, or null.</summary>
    public static string? TappedButtonId(InboundChannelMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.Type is ChannelMessageType.Interactive or ChannelMessageType.Button ? ReadButtonId(message.Metadata) : null;
    }

    /// <summary>Reads <paramref name="message"/>.</summary>
    public static ChannelApprovalReply Parse(InboundChannelMessage message, ChannelApprovalOptions options)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(options);

        // Checked first: audio never approves, whatever type or button data the message carries. A spoken no still rejects.
        if (message.IsFromVoice)
        {
            var said = Normalize(message.Text);
            if (options.NoWords.Any(word => Normalize(word) == said)) return new(ChannelApprovalReplyKind.No);
            var compact = said.Replace(" ", string.Empty, StringComparison.Ordinal);
            var isCode = compact.Length == 6 && compact.All(char.IsAsciiDigit);
            return new(isCode || IsSpokenYes(said, options)
                ? ChannelApprovalReplyKind.SpokenYes
                : ChannelApprovalReplyKind.Unclear);
        }

        if (message.Type is ChannelMessageType.Interactive or ChannelMessageType.Button
            && ReadButtonId(message.Metadata) is { } button)
        {
            if (TryReadButton(button, ApprovePrefix, out var approved)) return new(ChannelApprovalReplyKind.Yes, approved);
            if (TryReadButton(button, RejectPrefix, out var rejected)) return new(ChannelApprovalReplyKind.No, rejected);
            return new(ChannelApprovalReplyKind.Unclear);
        }

        if (message.Type != ChannelMessageType.Text || message.Attachments.Count > 0)
        {
            return new(ChannelApprovalReplyKind.Unclear);
        }

        var text = Normalize(message.Text);
        if (text.Length == 0) return new(ChannelApprovalReplyKind.Unclear);
        if (options.NoWords.Any(word => Normalize(word) == text)) return new(ChannelApprovalReplyKind.No);
        if (options.YesWords.Any(word => Normalize(word) == text)) return new(ChannelApprovalReplyKind.Yes);
        return new(ChannelApprovalReplyKind.Unclear);
    }

    private static bool TryReadButton(string id, string prefix, out Guid promptId)
    {
        promptId = Guid.Empty;
        return id.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(id[prefix.Length..], "N", out promptId);
    }

    private static string? ReadButtonId(JsonDocument metadata)
        => Read(metadata.RootElement, "interactive", "button_reply", "id") ?? Read(metadata.RootElement, "button", "payload");

    private static string? Read(JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            {
                return null;
            }
        }

        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    // Trimmed, lower case, without accents and without punctuation at the end.
    private static readonly string[] SpokenYesExtras = ["pode", "confirmo", "confirmado", "aprovado"];

    // "Sim, pode." is a yes too. It only ever earns the notice that audio does not approve.
    private static bool IsSpokenYes(string said, ChannelApprovalOptions options)
    {
        var words = said.Split([' ', ',', '.', ';', '!', '?'], StringSplitOptions.RemoveEmptyEntries);
        var yes = options.YesWords.Select(Normalize).Concat(SpokenYesExtras).ToHashSet(StringComparer.Ordinal);
        return options.YesWords.Any(word => Normalize(word) == said)
            || (words.Length > 0 && words.All(yes.Contains));
    }

    private static string Normalize(string? value)
    {
        var text = new StringBuilder();
        foreach (var character in (value ?? string.Empty).Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                text.Append(character);
            }
        }

        return text.ToString().TrimEnd('.', '!', '?', ',', ';', ' ');
    }
}
