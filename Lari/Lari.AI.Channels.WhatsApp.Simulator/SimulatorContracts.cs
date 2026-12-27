namespace Lari.AI.Channels.WhatsApp.Simulator;

/// <summary>Says whether the simulator may act. Everything in this package is inert while it answers <c>false</c>.</summary>
public interface IWhatsAppSimulatorGate
{
    /// <summary>True only in simulator mode, as of the last <see cref="RefreshAsync"/>.</summary>
    bool IsEnabled { get; }

    /// <summary>Reads again what can turn the simulator off while the host runs, and returns <see cref="IsEnabled"/>.</summary>
    ValueTask<bool> RefreshAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(IsEnabled);
}

/// <summary>A fake phone. Its number is in the <c>+55 00</c> range, which does not exist.</summary>
/// <param name="Id">Opaque id used in the API, so a number never travels in a URL.</param>
/// <param name="Name">Profile name sent with its messages.</param>
/// <param name="Number">The <c>wa_id</c>, digits only.</param>
/// <param name="Bsuid">Business-scoped user id, or null.</param>
/// <param name="OnlyBsuid">Sends without the phone number, only the business-scoped user id.</param>
public sealed record SimulatedPhone(string Id, string Name, string Number, string? Bsuid, bool OnlyBsuid);

/// <summary>A button or list row of a simulated message.</summary>
public sealed record SimulatedButton(string Id, string Title);

/// <summary>One message of a simulated conversation.</summary>
/// <param name="Id">The wamid.</param>
/// <param name="Inbound">True when the fake phone sent it.</param>
/// <param name="Type">The Graph message type.</param>
/// <param name="Text">Body, template name or caption.</param>
/// <param name="Buttons">Buttons or list rows the business sent.</param>
/// <param name="Status">Last delivery status of an outbound message.</param>
/// <param name="At">Simulator time of the message.</param>
/// <param name="ReplyToId">The <c>context.id</c>, when it quotes another message.</param>
public sealed record SimulatedMessage(
    string Id,
    bool Inbound,
    string Type,
    string Text,
    IReadOnlyList<SimulatedButton> Buttons,
    string? Status,
    DateTimeOffset At,
    string? ReplyToId = null)
{
    /// <summary>Always true: the console labels every message of the simulator.</summary>
    public bool Simulated => true;
}

/// <summary>What a fake phone sends.</summary>
/// <param name="PhoneId">The sending phone.</param>
/// <param name="Kind"><c>text</c>, <c>button_reply</c>, <c>list_reply</c>, <c>template_button</c>, <c>audio</c>, <c>image</c>, <c>document</c> or <c>reaction</c>.</param>
/// <param name="Text">Body, button title, template button text or emoji.</param>
/// <param name="ReplyToId">The message quoted (<c>context.id</c>) or reacted to.</param>
/// <param name="ButtonId">Button id, list row id or template button payload.</param>
/// <param name="Media">The file of an <c>audio</c>, <c>image</c> or <c>document</c> message; placeholder bytes when null.</param>
public sealed record SimulatedInbound(
    string PhoneId, string Kind, string? Text, string? ReplyToId = null, string? ButtonId = null, byte[]? Media = null);

/// <summary>A template of the fake catalogue.</summary>
/// <param name="Name">Template name.</param>
/// <param name="Status"><c>APPROVED</c>, <c>PENDING</c> or <c>REJECTED</c>. Only approved templates are sent.</param>
/// <param name="Category"><c>utility</c>, <c>marketing</c> or <c>authentication</c>.</param>
public sealed record SimulatedTemplate(string Name, string Status, string Category);

/// <summary>One step of the timeline, numbers masked.</summary>
/// <param name="At">Simulator time.</param>
/// <param name="Direction"><c>in</c> (to the webhook) or <c>out</c> (a Graph request).</param>
/// <param name="Payload">The body exchanged.</param>
/// <param name="Result"><c>accepted</c>, <c>rejected_signature</c>, <c>refused:&lt;code&gt;</c> or <c>http_&lt;status&gt;</c>.</param>
public sealed record SimulatorStep(DateTimeOffset At, string Direction, string Payload, string Result);

/// <summary>Simulated spend. It is kept apart from any real meter.</summary>
/// <param name="Delivered">Delivered messages per pricing category.</param>
/// <param name="FreeServiceUsed">Service messages covered by the monthly free allowance.</param>
/// <param name="TotalBrl">Simulated cost.</param>
public sealed record SimulatedSpend(IReadOnlyDictionary<string, int> Delivered, int FreeServiceUsed, decimal TotalBrl)
{
    /// <summary>Always true.</summary>
    public bool Simulated => true;
}

/// <summary>Settings of the simulator that can be changed while it runs.</summary>
public sealed class WhatsAppSimulatorSettings
{
    /// <summary>Delay between an accepted send and each following status (sent, delivered, read).</summary>
    public TimeSpan StatusDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Delivers the statuses of a message in reverse order.</summary>
    public bool OutOfOrderStatuses { get; set; }

    /// <summary>Service messages per month that cost nothing.</summary>
    public int FreeServiceMessages { get; set; } = 1000;

    /// <summary>Price per delivered message and category, in BRL. Estimates, editable.</summary>
    public Dictionary<string, decimal> PricesBrl { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["service"] = 0.04m,
        ["utility"] = 0.04m,
        ["authentication"] = 0.04m,
        ["marketing"] = 0.35m,
    };
}

/// <summary>Body of <c>POST .../simulator/phones</c>.</summary>
public sealed record CreateSimulatedPhoneRequest(string? Name, string? Number, string? Bsuid, bool OnlyBsuid);

/// <summary>Body of <c>POST .../simulator/commands</c>.</summary>
/// <param name="Name"><c>advanceClock</c>, <c>repeat</c>, <c>stale</c>, <c>badSignature</c>, <c>unknownNumber</c>, <c>burst</c>, <c>quoteOther</c>, <c>failNext</c> or <c>outOfOrder</c>.</param>
/// <param name="PhoneId">The phone, for the commands that send as one.</param>
/// <param name="Text">Message text, when the command sends one.</param>
/// <param name="Amount">Hours for <c>advanceClock</c>, messages for <c>burst</c>.</param>
public sealed record SimulatorCommandRequest(string? Name, string? PhoneId, string? Text, int? Amount);
