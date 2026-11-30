namespace Lari.AI.Channels.Domain;

/// <summary>
/// Metadata about one file attached to a channel message. The <see cref="Id"/>
/// is an internal reference owned by LARI (e.g. a downloaded media file) —
/// transport-provided temporary URLs must never be stored here or leaked
/// into agent context.
/// </summary>
public sealed record ChannelAttachment(
    string Id,
    ChannelMessageType Type,
    string MimeType,
    string? FileName = null,
    long? SizeBytes = null);
