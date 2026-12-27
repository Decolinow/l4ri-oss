namespace Lari.AI.Core.Webhooks;

/// <summary>Where a delivery stands.</summary>
public enum WebhookDeliveryStatus
{
    /// <summary>Waiting for its next attempt (the first one, or a retry after a failed attempt).</summary>
    Pending = 0,

    /// <summary>The receiver answered with a 2xx status.</summary>
    Succeeded = 1,

    /// <summary>The delivery will not be tried again: the receiver refused it for good, or every attempt of the retry policy failed. It can be resent by hand.</summary>
    Failed = 2
}

/// <summary>
/// An outbound webhook of a tenant: an address that receives signed notices of the events it subscribed to. The signing secret is stored
/// encrypted (the framework must read it back to sign) and is shown once, when the subscription is created or its secret rotated.
/// </summary>
/// <param name="Id">The subscription id.</param>
/// <param name="TenantId">The tenant, normalized (trimmed, lower case).</param>
/// <param name="Url">The https address that receives the notices.</param>
/// <param name="EventTypes">The event types delivered: exact names, a prefix with a trailing <c>.*</c> (for example <c>run.*</c>) or <c>*</c> for all.</param>
/// <param name="EncryptedSecret">The signing secret, encrypted with the secret encryption service of the host.</param>
/// <param name="SecretIv">The initialization vector of <paramref name="EncryptedSecret"/>.</param>
/// <param name="SecretHint">The last four characters of the secret, so an operator can tell two secrets apart. Not enough to sign.</param>
/// <param name="Enabled">When false no new delivery is created for the subscription.</param>
/// <param name="Description">An optional note.</param>
/// <param name="CreatedAt">When the subscription was created.</param>
/// <param name="CreatedBy">The user that created it.</param>
/// <param name="UpdatedAt">When it last changed.</param>
public sealed record WebhookSubscription(
    Guid Id,
    string TenantId,
    string Url,
    IReadOnlyList<string> EventTypes,
    string EncryptedSecret,
    string SecretIv,
    string SecretHint,
    bool Enabled,
    string? Description,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Whether the subscription wants an event of the given type.</summary>
    public bool Matches(string eventType)
        => Enabled && EventTypes.Any(pattern => WebhookEventTypes.Matches(pattern, eventType));
}

/// <summary>One try to send a delivery, kept in the delivery log.</summary>
/// <param name="Number">1 for the first try.</param>
/// <param name="At">When the try started.</param>
/// <param name="StatusCode">The HTTP status the receiver answered, or <c>null</c> when it did not answer.</param>
/// <param name="Error">What went wrong (a short text without the response body of the receiver), or <c>null</c> for a 2xx.</param>
/// <param name="DurationMs">How long the try took.</param>
public sealed record WebhookAttempt(int Number, DateTimeOffset At, int? StatusCode, string? Error, long DurationMs);

/// <summary>
/// One event addressed to one subscription, with the log of every attempt to send it. A manual resend creates a new delivery that points
/// back at the one it repeats.
/// </summary>
/// <param name="Id">The delivery id.</param>
/// <param name="TenantId">The tenant.</param>
/// <param name="SubscriptionId">The subscription it is addressed to.</param>
/// <param name="EventId">The id of the event; it stays the same across retries and resends, so a receiver can ignore one it already handled.</param>
/// <param name="EventType">The event type.</param>
/// <param name="Payload">The JSON body that is sent and signed.</param>
/// <param name="Status">Where the delivery stands.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="NextAttemptAt">When the next attempt is due while the delivery is pending.</param>
/// <param name="Attempts">The attempt log, oldest first.</param>
/// <param name="ResendOf">The delivery this one repeats; <c>null</c> for an original.</param>
/// <param name="LeasedUntil">While set and in the future, a worker owns the delivery and no other worker takes it.</param>
public sealed record WebhookDelivery(
    Guid Id,
    string TenantId,
    Guid SubscriptionId,
    string EventId,
    string EventType,
    string Payload,
    WebhookDeliveryStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset NextAttemptAt,
    IReadOnlyList<WebhookAttempt> Attempts,
    Guid? ResendOf = null,
    DateTimeOffset? LeasedUntil = null)
{
    /// <summary>How many attempts were made in all (the log keeps only the most recent ones, so this is the number of the last one).</summary>
    public int AttemptsMade => Attempts.Count == 0 ? 0 : Attempts[^1].Number;

    /// <summary>The time of the last attempt, or <c>null</c>.</summary>
    public DateTimeOffset? LastAttemptAt => Attempts.Count == 0 ? null : Attempts[^1].At;

    /// <summary>The last status code the receiver answered, or <c>null</c>.</summary>
    public int? LastStatusCode => Attempts.Count == 0 ? null : Attempts[^1].StatusCode;

    /// <summary>The error of the last attempt, or <c>null</c>.</summary>
    public string? LastError => Attempts.Count == 0 ? null : Attempts[^1].Error;
}

/// <summary>Event type names and the match rule of a subscription.</summary>
public static class WebhookEventTypes
{
    /// <summary>The event the test endpoint sends, to check an address and a signature without a real event.</summary>
    public const string Test = "webhook.test";

    /// <summary>The longest event type name.</summary>
    public const int MaxLength = 100;

    /// <summary>Whether an event type name is valid: lower-case words of letters, digits, dash and underscore joined by dots.</summary>
    public static bool IsValidName(string? name)
        => !string.IsNullOrEmpty(name) && name.Length <= MaxLength
            && name.Split('.').All(part => part.Length > 0 && part.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'));

    /// <summary>Whether a subscription pattern (<c>*</c>, an exact name or a <c>prefix.*</c>) is valid.</summary>
    public static bool IsValidPattern(string? pattern)
        => pattern == "*" || IsValidName(pattern) || (pattern is not null && pattern.EndsWith(".*", StringComparison.Ordinal) && IsValidName(pattern[..^2]));

    /// <summary>Whether <paramref name="pattern"/> selects <paramref name="eventType"/>.</summary>
    public static bool Matches(string pattern, string eventType)
        => pattern == "*"
            || string.Equals(pattern, eventType, StringComparison.Ordinal)
            || (pattern.EndsWith(".*", StringComparison.Ordinal) && eventType.StartsWith(pattern[..^1], StringComparison.Ordinal));
}
