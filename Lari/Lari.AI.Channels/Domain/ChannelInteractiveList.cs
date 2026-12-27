namespace Lari.AI.Channels.Domain;

/// <summary>
/// A list of choices of an interactive outbound message (WhatsApp "list"). <see cref="ButtonText"/> labels the control that
/// opens the list; <see cref="SectionTitle"/> optionally titles it.
/// </summary>
public sealed record ChannelInteractiveList(
    string ButtonText,
    IReadOnlyList<ChannelInteractiveListRow> Rows,
    string? SectionTitle = null);

/// <summary>One choice of a <see cref="ChannelInteractiveList"/>. <see cref="Id"/> is echoed back when the recipient picks it.</summary>
public sealed record ChannelInteractiveListRow(
    string Id,
    string Title,
    string? Description = null);
