using System.Text;
using System.Text.Json;
using Lari.AI.Channels.WhatsApp.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Simulator;

/// <summary>Delivers a signed body to the webhook of this host and returns the status code.</summary>
public interface ISimulatedWebhookTransport
{
    /// <summary>Posts <paramref name="body"/> with the given <c>X-Hub-Signature-256</c>.</summary>
    Task<int> PostAsync(string body, string signature, CancellationToken cancellationToken);
}

/// <summary>A refusal of the simulated Graph API, in Meta's error shape.</summary>
internal sealed record GraphRefusal(int Code, string Message, string Details);

/// <summary>
/// The state of the simulator: fake phones, their conversations, the template catalogue, pending statuses, the simulated
/// clock of the 24-hour window and the simulated spend. It plays Meta on both sides and keeps everything in memory.
/// </summary>
public sealed class WhatsAppSimulatorEngine(
    ISimulatedWebhookTransport transport,
    IOptions<WhatsAppOptions> options,
    TimeProvider clock)
{
    private const int MaxSteps = 200;
    private const int MaxMessages = 500;
    private const string UnknownNumber = "5500999999999";
    private static readonly string[] MediaKinds = ["audio", "image", "document"];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SimulatedPhone> _phones = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<SimulatedMessage>> _messages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastInbound = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> _aged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SimulatedTemplate> _templates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (byte[] Content, string MimeType)> _media = new(StringComparer.Ordinal);
    private readonly List<PendingStatus> _pending = [];
    private readonly List<SimulatorStep> _steps = [];
    private readonly Dictionary<string, int> _delivered = new(StringComparer.Ordinal);
    private readonly HashSet<string> _billed = new(StringComparer.Ordinal);
    private string? _lastBody;
    private (int Year, int Month) _month;
    private int _freeUsed;
    private decimal _totalBrl;
    private bool _failNext;

    private sealed record PendingStatus(DateTimeOffset Due, int Order, string MessageId, string Recipient, string Status, string Category);

    /// <summary>The adjustable settings.</summary>
    public WhatsAppSimulatorSettings Settings { get; } = new();

    /// <summary>The fake phones.</summary>
    public IReadOnlyList<SimulatedPhone> Phones
    {
        get { lock (_gate) { return _phones.Values.ToArray(); } }
    }

    /// <summary>The template catalogue.</summary>
    public IReadOnlyList<SimulatedTemplate> Templates
    {
        get { lock (_gate) { return _templates.Values.ToArray(); } }
    }

    /// <summary>The timeline, oldest first.</summary>
    public IReadOnlyList<SimulatorStep> Timeline
    {
        get { lock (_gate) { return _steps.ToArray(); } }
    }

    /// <summary>The simulated spend of the current month.</summary>
    public SimulatedSpend Spend
    {
        get { lock (_gate) { return new SimulatedSpend(new Dictionary<string, int>(_delivered), _freeUsed, _totalBrl); } }
    }

    /// <summary>A number as lists and the timeline show it: <c>+55 00 •••• 0001</c>.</summary>
    public static string Mask(string number) => number.Length < 8 ? "••••" : $"+{number[..2]} {number[2..4]} •••• {number[^4..]}";

    /// <summary>Adds a phone. A null number takes the next free one; a number outside <c>+55 00</c> is refused.</summary>
    public SimulatedPhone AddPhone(string name, string? number = null, string? bsuid = null, bool onlyBsuid = false)
    {
        lock (_gate)
        {
            var index = _phones.Count + 1;
            var digits = number is null ? $"55009{index:D8}" : new string(number.Where(char.IsAsciiDigit).ToArray());
            if (!digits.StartsWith("5500", StringComparison.Ordinal) || digits.Length is < 12 or > 13)
            {
                throw new ArgumentException("A simulated number is in the +55 00 range.", nameof(number));
            }

            if (onlyBsuid && string.IsNullOrWhiteSpace(bsuid))
            {
                throw new ArgumentException("A phone without number needs a BSUID.", nameof(bsuid));
            }

            var phone = new SimulatedPhone($"p{index}", name, digits, bsuid, onlyBsuid);
            _phones[phone.Id] = phone;
            _messages[phone.Id] = [];
            return phone;
        }
    }

    /// <summary>The conversation of a phone, or null when there is no such phone.</summary>
    public IReadOnlyList<SimulatedMessage>? Conversation(string phoneId)
    {
        lock (_gate) { return _messages.TryGetValue(phoneId, out var list) ? list.ToArray() : null; }
    }

    /// <summary>Creates or replaces a template.</summary>
    public void SetTemplate(SimulatedTemplate template)
    {
        lock (_gate) { _templates[template.Name] = template; }
    }

    /// <summary>Makes the next accepted send end as <c>failed</c>.</summary>
    public void FailNext()
    {
        lock (_gate) { _failNext = true; }
    }

    /// <summary>Ages the service window of every phone. A new message of a phone resets its window.</summary>
    public void AdvanceClock(TimeSpan by)
    {
        lock (_gate)
        {
            foreach (var number in _lastInbound.Keys)
            {
                _aged[number] = _aged.GetValueOrDefault(number) + by;
            }
        }
    }

    /// <summary>The time the service window of a recipient is judged at.</summary>
    public DateTimeOffset NowFor(string recipient, DateTimeOffset now)
    {
        lock (_gate) { return now + _aged.GetValueOrDefault(recipient); }
    }

    /// <summary>Sends a message from a fake phone through the webhook and returns the HTTP status.</summary>
    public Task<int> SendAsync(SimulatedInbound inbound, CancellationToken cancellationToken)
        => SendAsync(Find(inbound.PhoneId), inbound, TimeSpan.Zero, cancellationToken);

    /// <summary>Posts the last inbound body again, same wamid.</summary>
    public Task<int> RepeatLastAsync(CancellationToken cancellationToken)
    {
        string? body;
        lock (_gate) { body = _lastBody; }
        return body is null
            ? throw new InvalidOperationException("Nothing was sent yet.")
            : PostAsync(body, Secret(), cancellationToken);
    }

    /// <summary>A new message stamped two hours ago.</summary>
    public Task<int> SendStaleAsync(string phoneId, string text, CancellationToken cancellationToken)
        => SendAsync(Find(phoneId), new SimulatedInbound(phoneId, "text", text), TimeSpan.FromHours(2), cancellationToken);

    /// <summary>A well-formed message signed with the wrong secret.</summary>
    public Task<int> SendBadSignatureAsync(string phoneId, string text, CancellationToken cancellationToken)
    {
        var (body, _) = Build(Find(phoneId), new SimulatedInbound(phoneId, "text", text), clock.GetUtcNow(), NewId("IN"), null);
        return PostAsync(body, "not-the-app-secret", cancellationToken);
    }

    /// <summary>A message from a number that is not one of the phones.</summary>
    public Task<int> SendFromUnknownAsync(string text, CancellationToken cancellationToken)
        => SendAsync(
            new SimulatedPhone(string.Empty, "Desconhecido", UnknownNumber, null, false),
            new SimulatedInbound(string.Empty, "text", text),
            TimeSpan.Zero,
            cancellationToken);

    /// <summary>Sends <paramref name="count"/> messages in a row.</summary>
    public async Task<IReadOnlyList<int>> SendBurstAsync(string phoneId, int count, CancellationToken cancellationToken)
    {
        var results = new List<int>();
        for (var i = 1; i <= Math.Clamp(count, 1, 200); i++)
        {
            results.Add(await SendAsync(new SimulatedInbound(phoneId, "text", $"rajada {i}"), cancellationToken));
        }

        return results;
    }

    /// <summary>A reply that quotes a message that was never sent to this phone.</summary>
    public Task<int> SendQuotingOtherAsync(string phoneId, string text, CancellationToken cancellationToken)
        => SendAsync(new SimulatedInbound(phoneId, "text", text, NewId("OTHER")), cancellationToken);

    /// <summary>Posts the statuses that are due. Returns how many were posted.</summary>
    public async Task<int> PumpStatusesAsync(CancellationToken cancellationToken)
    {
        PendingStatus[] due;
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            due = _pending.Where(s => s.Due <= now).OrderBy(s => s.Due).ThenBy(s => s.Order).ToArray();
            _pending.RemoveAll(s => due.Contains(s));
        }

        foreach (var status in due)
        {
            object[]? errors = status.Status == "failed"
                ? [new { code = 131026, title = "Message undeliverable", message = "Message undeliverable" }]
                : null;
            var body = MetaWebhookPayloads.Envelope(new
            {
                messaging_product = "whatsapp",
                metadata = Metadata(),
                statuses = new[]
                {
                    new
                    {
                        id = status.MessageId,
                        status = status.Status,
                        timestamp = MetaWebhookPayloads.Unix(now),
                        recipient_id = status.Recipient,
                        pricing = status.Status is "sent" or "delivered"
                            ? new { billable = true, pricing_model = "PMP", category = status.Category }
                            : null,
                        errors
                    }
                }
            });
            Apply(status, now);
            await PostAsync(body, Secret(), cancellationToken);
        }

        return due.Length;
    }

    /// <summary>Takes one send request of the Graph API: applies Meta's limits, records it and schedules its statuses.</summary>
    internal (string? MessageId, GraphRefusal? Refusal) AcceptSend(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var type = Read(root, "type") ?? "text";
        var now = clock.GetUtcNow();

        lock (_gate)
        {
            // A send by business-scoped user id names the same fake phone.
            var recipient = Read(root, "recipient");
            var to = Read(root, "to")
                ?? _phones.Values.FirstOrDefault(p => p.Bsuid is not null && p.Bsuid == recipient)?.Number
                ?? recipient ?? string.Empty;
            var (text, buttons, category, refusal) = Inspect(root, type);
            if (refusal is null && type != "template"
                && !(_lastInbound.TryGetValue(to, out var last) && now + _aged.GetValueOrDefault(to) < last.AddHours(24)))
            {
                refusal = new GraphRefusal(131047, "Re-engagement message",
                    "Message failed to send because more than 24 hours have passed since the customer last replied to this number.");
            }

            if (refusal is not null)
            {
                Record(now, "out", payload, $"refused:{refusal.Code}");
                return (null, refusal);
            }

            var id = NewId("OUT");
            if (_phones.Values.FirstOrDefault(p => p.Number == to) is { } phone)
            {
                Add(phone.Id, new SimulatedMessage(id, false, type, text, buttons, null, now,
                    root.TryGetProperty("context", out var context) && context.ValueKind == JsonValueKind.Object
                        ? Read(context, "message_id")
                        : null));
            }

            string[] statuses = _failNext ? ["sent", "failed"] : ["sent", "delivered", "read"];
            _failNext = false;
            for (var i = 0; i < statuses.Length; i++)
            {
                var position = Settings.OutOfOrderStatuses ? statuses.Length - 1 - i : i;
                _pending.Add(new PendingStatus(now + (Settings.StatusDelay * (position + 1)), position, id, to, statuses[i], category));
            }

            Record(now, "out", payload, "accepted");
            return (id, null);
        }
    }

    /// <summary>Takes a media upload of the business and returns its media id.</summary>
    internal string AcceptUpload(byte[] content, string mimeType)
    {
        var id = "sim-" + Guid.NewGuid().ToString("N");
        lock (_gate) { _media[id] = (content, mimeType); }
        return id;
    }

    /// <summary>Bytes of a media file a fake phone sent or the business uploaded.</summary>
    internal (byte[] Content, string MimeType)? Media(string mediaId)
    {
        lock (_gate) { return _media.TryGetValue(mediaId, out var media) ? media : null; }
    }

    // Callers hold the lock.
    private (string Text, IReadOnlyList<SimulatedButton> Buttons, string Category, GraphRefusal? Refusal) Inspect(JsonElement root, string type)
    {
        static GraphRefusal Invalid(string details) => new(131009, "Parameter value is not valid", details);
        IReadOnlyList<SimulatedButton> none = [];

        if (type == "template")
        {
            var name = Read(root.GetProperty("template"), "name") ?? string.Empty;
            return _templates.TryGetValue(name, out var template) && template.Status == "APPROVED"
                ? (name, none, template.Category, null)
                : (name, none, "utility", new GraphRefusal(132001, "Template name does not exist in the translation",
                    $"Template '{name}' is not approved."));
        }

        if (type == "text")
        {
            var body = Read(root.GetProperty("text"), "body") ?? string.Empty;
            return (body, none, "service", body.Length > 4096 ? Invalid("The text body is limited to 4096 characters.") : null);
        }

        if (type != "interactive")
        {
            var caption = root.TryGetProperty(type, out var media) ? Read(media, "caption") : null;
            return (caption ?? $"[{type}]", none, "service", null);
        }

        var interactive = root.GetProperty("interactive");
        var text = Read(interactive.GetProperty("body"), "text") ?? string.Empty;
        var action = interactive.GetProperty("action");
        var buttons = new List<SimulatedButton>();
        var maxBody = Read(interactive, "type") == "list" ? 4096 : 1024;
        GraphRefusal? refusal = text.Length > maxBody ? Invalid($"The interactive body is limited to {maxBody} characters.") : null;

        switch (Read(interactive, "type"))
        {
            case "button":
                buttons.AddRange(action.GetProperty("buttons").EnumerateArray()
                    .Select(b => b.GetProperty("reply"))
                    .Select(b => new SimulatedButton(Read(b, "id") ?? string.Empty, Read(b, "title") ?? string.Empty)));
                if (buttons.Count is < 1 or > 3 || buttons.Any(b => b.Title.Length is 0 or > 20))
                {
                    refusal ??= Invalid("1 to 3 buttons, each title up to 20 characters.");
                }

                break;
            case "list":
                buttons.AddRange(action.GetProperty("sections").EnumerateArray()
                    .SelectMany(s => s.GetProperty("rows").EnumerateArray())
                    .Select(r => new SimulatedButton(Read(r, "id") ?? string.Empty, Read(r, "title") ?? string.Empty)));
                if (buttons.Count is < 1 or > 10 || buttons.Any(b => b.Title.Length is 0 or > 24))
                {
                    refusal ??= Invalid("1 to 10 rows, each title up to 24 characters.");
                }

                break;
            case "cta_url":
                var parameters = action.GetProperty("parameters");
                var label = Read(parameters, "display_text") ?? string.Empty;
                buttons.Add(new SimulatedButton(Read(parameters, "url") ?? string.Empty, label));
                if (label.Length is 0 or > 20)
                {
                    refusal ??= Invalid("The link button text is limited to 20 characters.");
                }

                break;
        }

        return (text, buttons, "service", refusal);
    }

    private async Task<int> SendAsync(SimulatedPhone phone, SimulatedInbound inbound, TimeSpan age, CancellationToken cancellationToken)
    {
        var at = clock.GetUtcNow() - age;
        var mediaId = MediaKinds.Contains(inbound.Kind) ? "sim-" + Guid.NewGuid().ToString("N") : null;
        var (body, message) = Build(phone, inbound, at, NewId("IN"), mediaId);
        lock (_gate)
        {
            if (mediaId is not null)
            {
                _media[mediaId] = (inbound.Media ?? Encoding.UTF8.GetBytes("simulated " + inbound.Kind), MimeType(inbound.Kind));
            }

            // Registered before the post: the answer may be sent as soon as the webhook stored the message.
            if (age == TimeSpan.Zero)
            {
                _lastInbound[phone.Number] = at;
                _aged.Remove(phone.Number);
            }

            if (_messages.ContainsKey(phone.Id))
            {
                Add(phone.Id, message);
            }

            _lastBody = body;
        }

        return await PostAsync(body, Secret(), cancellationToken);
    }

    private (string Body, SimulatedMessage Message) Build(
        SimulatedPhone phone, SimulatedInbound inbound, DateTimeOffset at, string id, string? mediaId)
    {
        var message = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["timestamp"] = MetaWebhookPayloads.Unix(at),
        };
        var contact = new Dictionary<string, object?> { ["profile"] = new { name = phone.Name } };
        if (!phone.OnlyBsuid)
        {
            message["from"] = phone.Number;
            contact["wa_id"] = phone.Number;
        }

        if (phone.Bsuid is not null)
        {
            message["from_user_id"] = phone.Bsuid;
            contact["user_id"] = phone.Bsuid;
        }

        if (inbound.ReplyToId is not null && inbound.Kind != "reaction")
        {
            message["context"] = new { id = inbound.ReplyToId };
        }

        var type = inbound.Kind;
        var text = inbound.Text ?? string.Empty;
        switch (inbound.Kind)
        {
            case "text":
                message["text"] = new { body = text };
                break;
            case "button_reply":
            case "list_reply":
                type = "interactive";
                message["interactive"] = new Dictionary<string, object?>
                {
                    ["type"] = inbound.Kind,
                    [inbound.Kind] = new { id = inbound.ButtonId, title = text },
                };
                break;
            case "template_button":
                type = "button";
                message["button"] = new { payload = inbound.ButtonId, text };
                break;
            case "audio":
                message[type] = new { id = mediaId, mime_type = MimeType(type) };
                break;
            case "image":
            case "document":
                // What was written with the file is its caption, as Meta sends it.
                message[type] = new { id = mediaId, mime_type = MimeType(type), caption = text.Length == 0 ? null : text };
                break;
            case "reaction":
                message["reaction"] = new { message_id = inbound.ReplyToId, emoji = text };
                break;
            default:
                throw new ArgumentException($"Unknown kind '{inbound.Kind}'.", nameof(inbound));
        }

        message["type"] = type;
        var body = MetaWebhookPayloads.Envelope(new
        {
            messaging_product = "whatsapp",
            metadata = Metadata(),
            contacts = new[] { contact },
            messages = new[] { message }
        });
        return (body, new SimulatedMessage(id, true, type, text, [], null, at, inbound.ReplyToId));
    }

    private async Task<int> PostAsync(string body, string secret, CancellationToken cancellationToken)
    {
        var status = await transport.PostAsync(body, MetaWebhookPayloads.Sign(body, secret), cancellationToken);
        lock (_gate)
        {
            Record(clock.GetUtcNow(), "in", body, status switch
            {
                200 => "accepted",
                401 => "rejected_signature",
                _ => $"http_{status}",
            });
        }

        return status;
    }

    private void Apply(PendingStatus status, DateTimeOffset now)
    {
        lock (_gate)
        {
            foreach (var list in _messages.Values)
            {
                var index = list.FindIndex(m => m.Id == status.MessageId);
                if (index >= 0 && Rank(status.Status) > Rank(list[index].Status))
                {
                    list[index] = list[index] with { Status = status.Status };
                }
            }

            if (status.Status != "delivered" || !_billed.Add(status.MessageId))
            {
                return;
            }

            if (_month != (now.Year, now.Month))
            {
                _month = (now.Year, now.Month);
                _delivered.Clear();
                _freeUsed = 0;
                _totalBrl = 0;
            }

            _delivered[status.Category] = _delivered.GetValueOrDefault(status.Category) + 1;
            if (status.Category == "service" && _freeUsed < Settings.FreeServiceMessages)
            {
                _freeUsed++;
            }
            else
            {
                _totalBrl += Settings.PricesBrl.GetValueOrDefault(status.Category);
            }
        }
    }

    private static int Rank(string? status) => status switch
    {
        "sent" => 1,
        "delivered" => 2,
        "read" => 3,
        "failed" => 4,
        _ => 0,
    };

    private SimulatedPhone Find(string phoneId)
    {
        lock (_gate)
        {
            return _phones.TryGetValue(phoneId, out var phone) ? phone : throw new KeyNotFoundException("No such simulated phone.");
        }
    }

    // Callers hold the lock.
    private void Add(string phoneId, SimulatedMessage message)
    {
        var list = _messages[phoneId];
        list.Add(message);
        if (list.Count > MaxMessages)
        {
            list.RemoveAt(0);
        }
    }

    // Callers hold the lock.
    private void Record(DateTimeOffset at, string direction, string payload, string result)
    {
        foreach (var number in _phones.Values.Select(p => p.Number).Append(UnknownNumber))
        {
            payload = payload.Replace(number, Mask(number), StringComparison.Ordinal);
        }

        _steps.Add(new SimulatorStep(at, direction, payload, result));
        if (_steps.Count > MaxSteps)
        {
            _steps.RemoveAt(0);
        }
    }

    private object Metadata() => new { display_phone_number = "5500000000000", phone_number_id = options.Value.PhoneNumberId };

    private string Secret() => options.Value.AppSecret ?? string.Empty;

    private static string NewId(string direction) => $"wamid.SIM-{direction}-{Guid.NewGuid():N}";

    private static string MimeType(string kind) => kind switch
    {
        "audio" => "audio/ogg",
        "image" => "image/png",
        _ => "application/pdf",
    };

    private static string? Read(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
