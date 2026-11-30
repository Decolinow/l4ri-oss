namespace Lari.AI.Core.Identity.Authentication;

/// <summary>
/// What a user needs to add the authenticator to an app, returned when enrollment starts and before it is confirmed.
/// </summary>
/// <param name="Secret">The shared secret, Base32-encoded.</param>
/// <param name="OtpAuthUri">The <c>otpauth://</c> URI for QR codes.</param>
public sealed record MfaEnrollmentResult(string Secret, string OtpAuthUri)
{
    /// <summary>
    /// Redacts both <see cref="Secret"/> and <see cref="OtpAuthUri"/>, because the URI embeds the secret as a query parameter.
    /// </summary>
    public override string ToString() =>
        "MfaEnrollmentResult { Secret = <redacted>, OtpAuthUri = <redacted> }";
}
