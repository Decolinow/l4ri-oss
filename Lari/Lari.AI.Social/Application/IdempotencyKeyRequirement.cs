using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Application;

/// <summary>
/// The rule every publishing adapter applies: a post carries an explicit, nonblank idempotency key that is unique per
/// intended post and identical on every retry of that post. No key is derived from the caption or the media.
/// </summary>
public static class IdempotencyKeyRequirement
{
    /// <summary>The failure code of a publish that carries no usable key.</summary>
    public const string MissingKeyCode = "missing_idempotency_key";

    /// <summary>The failure text of a publish that carries no usable key.</summary>
    public const string MissingKeyMessage = "An idempotency key is required and must be unique per intended post.";

    /// <summary>
    /// Returns the non-retryable <see cref="MissingKeyCode"/> failure when the content has no key or only whitespace;
    /// null when the key is usable.
    /// </summary>
    public static PublishResult? Check(PublishableContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return string.IsNullOrWhiteSpace(content.IdempotencyKey)
            ? PublishResult.Failure(MissingKeyCode, MissingKeyMessage, retryable: false)
            : null;
    }
}
