using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Authentication;

/// <summary>
/// The outcome of a successful sign-in.
/// </summary>
/// <param name="AccessToken">The bearer token the client sends on later requests.</param>
/// <param name="ExpiresAt">When the token stops being valid.</param>
/// <param name="Profile">The signed-in user.</param>
public sealed record AuthenticationResult(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    UserAccessProfile Profile)
{
    /// <summary>
    /// Prints the expiry and profile but redacts <see cref="AccessToken"/>, so the result can be logged safely.
    /// </summary>
    public override string ToString() =>
        $"AuthenticationResult {{ AccessToken = <redacted>, ExpiresAt = {ExpiresAt}, Profile = {Profile} }}";
}
