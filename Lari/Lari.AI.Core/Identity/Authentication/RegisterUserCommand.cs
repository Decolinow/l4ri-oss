namespace Lari.AI.Core.Identity.Authentication;

/// <param name="ProfileIds">The access profiles the new user holds in the tenant (the caller has already checked that they exist and may be granted).</param>
/// <param name="HostPermissions">Direct host-level grants for the membership (<see cref="Domain.LariPermissions.HostLevel"/>); any other id is ignored.</param>
public sealed record RegisterUserCommand(
    string TenantId,
    string Email,
    string DisplayName,
    string Password,
    IReadOnlyList<string>? ProfileIds = null,
    IReadOnlyList<string>? HostPermissions = null,
    string? UserName = null)
{
    /// <summary>
    /// Throws <see cref="ArgumentException"/> when the required fields, the password length or the
    /// username shape are invalid. Performs no I/O, so callers can reject a command before writing
    /// any state.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(TenantId)
            || string.IsNullOrWhiteSpace(Email)
            || string.IsNullOrWhiteSpace(DisplayName)
            || string.IsNullOrEmpty(Password)
            || Password.Length < 10)
        {
            throw new ArgumentException(
                "Tenant, email, name, and a password of at least 10 characters are required.");
        }

        var userName = (UserName ?? Email.Trim().Split('@')[0]).Trim().ToLowerInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(
                userName,
                "^[a-z0-9][a-z0-9._-]{2,31}$",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant))
        {
            throw new ArgumentException(
                "The username must be 3 to 32 characters and use only letters, numbers, period, hyphen, or underscore.");
        }
    }

    /// <summary>
    /// Prints every member except <see cref="Password"/>, which is redacted so the command can be logged safely.
    /// </summary>
    public override string ToString() =>
        $"RegisterUserCommand {{ TenantId = {TenantId}, Email = {Email}, DisplayName = {DisplayName}, Password = <redacted>, ProfileIds = {(ProfileIds is null ? "null" : string.Join(", ", ProfileIds))}, HostPermissions = {(HostPermissions is null ? "null" : string.Join(", ", HostPermissions))}, UserName = {UserName} }}";
}
