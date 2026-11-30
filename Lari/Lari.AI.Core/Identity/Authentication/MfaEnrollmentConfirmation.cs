namespace Lari.AI.Core.Identity.Authentication;

/// <summary>
/// The result of confirming a multi-factor enrollment.
/// </summary>
/// <param name="RecoveryCodes">One-time recovery codes. They are shown once and only their hashes are stored.</param>
public sealed record MfaEnrollmentConfirmation(IReadOnlyList<string> RecoveryCodes);
