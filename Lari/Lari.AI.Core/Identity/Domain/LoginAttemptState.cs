namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// The failed-login counter of one login key, used to lock an account temporarily.
/// </summary>
/// <param name="FailureCount">Consecutive failed attempts.</param>
/// <param name="LockedUntil">When the lock ends; <c>null</c> when not locked.</param>
public sealed record LoginAttemptState(int FailureCount, DateTimeOffset? LockedUntil);
