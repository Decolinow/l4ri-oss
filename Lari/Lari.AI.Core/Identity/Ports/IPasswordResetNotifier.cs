namespace Lari.AI.Core.Identity.Ports;

/// <summary>A reset token to deliver to the owner of an account.</summary>
/// <param name="TenantId">The tenant of the account.</param>
/// <param name="UserId">The account.</param>
/// <param name="Email">Where the message goes.</param>
/// <param name="DisplayName">The name to greet.</param>
/// <param name="Token">The single-use token for <c>POST api/auth/password/reset</c>. A secret: never log it.</param>
/// <param name="ExpiresAt">When the token stops working.</param>
public sealed record PasswordResetNotification(
    string TenantId,
    string UserId,
    string Email,
    string DisplayName,
    string Token,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Delivers password reset tokens, for example by email. A host registers one to offer self-service password recovery; without it
/// only an administrator can issue a reset token.
/// </summary>
public interface IPasswordResetNotifier
{
    /// <summary>Sends the message.</summary>
    Task SendAsync(PasswordResetNotification notification, CancellationToken cancellationToken = default);
}
