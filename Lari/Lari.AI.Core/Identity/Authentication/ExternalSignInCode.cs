namespace Lari.AI.Core.Identity.Authentication;

/// <summary>
/// A short-lived, single-use code that lets a client finish a sign-in made through an external identity provider. Only a hash of the code is kept.
/// </summary>
/// <param name="CodeHash">Hash of the code.</param>
/// <param name="TenantId">The tenant the code belongs to.</param>
/// <param name="UserId">The user the code signs in.</param>
/// <param name="ExpiresAt">When the code stops being redeemable.</param>
public sealed record ExternalSignInCode(
    string CodeHash,
    string TenantId,
    string UserId,
    DateTimeOffset ExpiresAt);
