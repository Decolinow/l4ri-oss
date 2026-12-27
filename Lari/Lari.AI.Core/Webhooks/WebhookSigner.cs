using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Core.Webhooks;

/// <summary>The result of checking the signature headers of a received webhook.</summary>
public enum WebhookVerification
{
    /// <summary>The signature matches and the timestamp is inside the tolerance.</summary>
    Valid = 0,

    /// <summary>A header is missing or not in the documented form.</summary>
    Malformed = 1,

    /// <summary>The signature does not match the body: wrong secret or a body that changed.</summary>
    InvalidSignature = 2,

    /// <summary>The signature is correct but the timestamp is older (or later) than the tolerance: a replay, or a clock that is far off.</summary>
    StaleTimestamp = 3
}

/// <summary>
/// Signs and verifies outbound webhooks. A delivery carries three headers: <c>Lari-Webhook-Id</c> (the event id), <c>Lari-Webhook-Timestamp</c>
/// (Unix seconds when the attempt was signed) and <c>Lari-Webhook-Signature</c>, <c>v1=</c> followed by the lower-case hex HMAC-SHA256, keyed
/// with the subscription secret, of <c>{timestamp}.{body}</c>. Binding the timestamp into the signature stops a captured request from being
/// replayed later; a receiver rejects a timestamp outside its tolerance (five minutes by default) and ignores an event id it already handled.
/// </summary>
public static class WebhookSigner
{
    /// <summary>Header with the event id.</summary>
    public const string IdHeader = "Lari-Webhook-Id";

    /// <summary>Header with the id of this delivery (differs from the event id after a manual resend).</summary>
    public const string DeliveryHeader = "Lari-Webhook-Delivery";

    /// <summary>Header with the event type.</summary>
    public const string EventHeader = "Lari-Webhook-Event";

    /// <summary>Header with the Unix timestamp, in seconds, the attempt was signed at.</summary>
    public const string TimestampHeader = "Lari-Webhook-Timestamp";

    /// <summary>Header with the signature.</summary>
    public const string SignatureHeader = "Lari-Webhook-Signature";

    /// <summary>The signature scheme version, the prefix of the signature value.</summary>
    public const string Version = "v1";

    /// <summary>How far a timestamp may be from the receiver's clock, by default.</summary>
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

    /// <summary>The signature value for a body signed at <paramref name="timestamp"/> (Unix seconds).</summary>
    public static string Sign(string secret, long timestamp, string body)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        ArgumentNullException.ThrowIfNull(body);
        var key = Encoding.UTF8.GetBytes(secret);
        var message = Encoding.UTF8.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture) + "." + body);
        return Version + "=" + Convert.ToHexStringLower(HMACSHA256.HashData(key, message));
    }

    /// <summary>
    /// Checks the headers of a received webhook against <paramref name="body"/>, the raw body exactly as received. Several signatures separated
    /// by a space (during a secret rotation) are accepted when one of them matches.
    /// </summary>
    public static WebhookVerification Verify(
        string secret, string? timestampHeader, string? signatureHeader, string body, DateTimeOffset now, TimeSpan? tolerance = null)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader)
            || !long.TryParse(timestampHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp))
        {
            return WebhookVerification.Malformed;
        }

        var expected = Encoding.UTF8.GetBytes(Sign(secret, timestamp, body));
        var matched = false;
        foreach (var candidate in signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Every candidate is compared, in constant time, so the check does not leak where a mismatch starts.
            matched |= CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(candidate));
        }

        if (!matched)
        {
            return WebhookVerification.InvalidSignature;
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(timestamp);
        return age.Duration() > (tolerance ?? DefaultTolerance) ? WebhookVerification.StaleTimestamp : WebhookVerification.Valid;
    }
}

/// <summary>
/// Receiver-side helper for a service that gets Lari webhooks: verifies the signature and the timestamp and refuses an event id it has
/// already accepted inside the tolerance window, which is the replay protection a signature alone cannot give.
/// </summary>
public sealed class WebhookReceiver
{
    private readonly string _secret;
    private readonly TimeSpan _tolerance;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Creates a receiver for the secret of one subscription.</summary>
    public WebhookReceiver(string secret, TimeSpan? tolerance = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        _secret = secret;
        _tolerance = tolerance ?? WebhookSigner.DefaultTolerance;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Whether the webhook is authentic, recent and new. <c>Valid</c> is returned once per event id inside the tolerance window; the same event
    /// again is <see cref="WebhookReceiveResult.Replay"/>.
    /// </summary>
    public WebhookReceiveResult Receive(string? eventId, string? timestampHeader, string? signatureHeader, string body)
    {
        var now = _time.GetUtcNow();
        var verification = WebhookSigner.Verify(_secret, timestampHeader, signatureHeader, body, now, _tolerance);
        if (verification != WebhookVerification.Valid)
        {
            return verification switch
            {
                WebhookVerification.StaleTimestamp => WebhookReceiveResult.Stale,
                WebhookVerification.Malformed => WebhookReceiveResult.Malformed,
                _ => WebhookReceiveResult.InvalidSignature
            };
        }

        if (string.IsNullOrWhiteSpace(eventId))
        {
            return WebhookReceiveResult.Malformed;
        }

        lock (_gate)
        {
            foreach (var key in _seen.Where(pair => now - pair.Value > _tolerance * 2).Select(pair => pair.Key).ToList())
            {
                _seen.Remove(key);
            }

            if (!_seen.TryAdd(eventId, now))
            {
                return WebhookReceiveResult.Replay;
            }
        }

        return WebhookReceiveResult.Accepted;
    }
}

/// <summary>The outcome of <see cref="WebhookReceiver.Receive"/>.</summary>
public enum WebhookReceiveResult
{
    /// <summary>Authentic, recent and not seen before: process it.</summary>
    Accepted = 0,

    /// <summary>A header is missing or malformed.</summary>
    Malformed = 1,

    /// <summary>The signature does not match.</summary>
    InvalidSignature = 2,

    /// <summary>The timestamp is outside the tolerance.</summary>
    Stale = 3,

    /// <summary>An event with this id was already accepted: ignore it (answer 2xx so the sender stops retrying).</summary>
    Replay = 4
}
