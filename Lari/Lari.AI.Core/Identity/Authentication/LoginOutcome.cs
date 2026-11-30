namespace Lari.AI.Core.Identity.Authentication;

/// <summary>
/// The result of a password login: either a session, or a second-factor challenge.
/// </summary>
/// <param name="Session">The session when the login is complete; <c>null</c> when a multi-factor code is still required.</param>
/// <param name="MfaChallengeCode">The challenge to answer with a one-time code when <paramref name="Session"/> is <c>null</c>; otherwise <c>null</c>.</param>
public sealed record LoginOutcome(
    AuthenticationResult? Session,
    string? MfaChallengeCode);
