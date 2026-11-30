namespace Lari.AI.Channels.Domain;

/// <summary>
/// High-level content type of a channel message. Transport adapters map
/// their native message kinds onto these values (e.g. WhatsApp "image"
/// → <see cref="Image"/>).
/// </summary>
public enum ChannelMessageType
{
    /// <summary>Plain text message.</summary>
    Text,
    /// <summary>Audio or voice note.</summary>
    Audio,
    /// <summary>Image attachment.</summary>
    Image,
    /// <summary>Document or file attachment.</summary>
    Document,
    /// <summary>Video attachment.</summary>
    Video,
    /// <summary>Sticker.</summary>
    Sticker,
    /// <summary>Shared location.</summary>
    Location,
    /// <summary>Shared contact card(s).</summary>
    Contacts,
    /// <summary>Reply to an interactive message (for example a list or reply-button selection).</summary>
    Interactive,
    /// <summary>Emoji reaction to an earlier message.</summary>
    Reaction,
    /// <summary>Tap on a quick-reply button of a template message.</summary>
    Button,
    /// <summary>Any native kind the adapter does not map.</summary>
    Unknown,
}
