namespace Lari.AI.Core.Identity.Authentication;

/// <summary>A single-use password reset token and when it expires. The token is a secret.</summary>
/// <param name="Token">The token.</param>
/// <param name="ExpiresAt">When it stops working.</param>
public sealed record PasswordResetTicket(string Token, DateTimeOffset ExpiresAt);
