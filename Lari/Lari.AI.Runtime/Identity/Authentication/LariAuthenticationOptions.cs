namespace Lari.AI.Runtime.Identity.Authentication;

/// <summary>
/// Session, password, lockout and second factor rules of <see cref="PasswordAuthenticationService"/>, bound from <c>Lari:Authentication</c>.
/// </summary>
public sealed class LariAuthenticationOptions
{
    /// <summary>Configuration section the options are bound from.</summary>
    public const string SectionName = "Lari:Authentication";

    /// <summary>The shortest password the service accepts; also the floor of <see cref="MinimumPasswordLength"/>.</summary>
    public const int PasswordLengthFloor = 10;

    /// <summary>How long a session lasts, in minutes. Default 720 (12 hours); at least 1.</summary>
    public int SessionLifetimeMinutes { get; set; } = 720;

    /// <summary>The shortest password accepted when an account is created or its password changed. Default 10, which is also the lowest allowed value.</summary>
    public int MinimumPasswordLength { get; set; } = PasswordLengthFloor;

    /// <summary>
    /// How long a session may stay unused before it ends, in minutes. Each use moves the end forward, never past
    /// <see cref="SessionLifetimeMinutes"/>. Default 60; 0 turns the idle limit off.
    /// </summary>
    public int IdleTimeoutMinutes { get; set; } = 60;

    /// <summary>
    /// Whether an account that holds the Administrator profile (or manages tenants) and signs in with a local password must have a
    /// second factor: without one its sessions only reach the account routes until it enrolls, and it cannot turn the factor off.
    /// Accounts that sign in with an external provider rely on that provider. Has no effect on a host that cannot encrypt the
    /// factor secret. Default <c>false</c>.
    /// </summary>
    public bool RequireMfaForAdministrators { get; set; }

    /// <summary>Failed sign-ins (or wrong current passwords) per tenant and identifier that start a lockout. Default 5; at least 1.</summary>
    public int MaxFailedSignIns { get; set; } = 5;

    /// <summary>How long an identifier stays locked after <see cref="MaxFailedSignIns"/> failures, in minutes. Default 15; at least 1.</summary>
    public int LockoutMinutes { get; set; } = 15;

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value is outside its range.</summary>
    public void Validate()
    {
        Require(SessionLifetimeMinutes >= 1, nameof(SessionLifetimeMinutes), "at least 1");
        Require(IdleTimeoutMinutes >= 0, nameof(IdleTimeoutMinutes), "0 (off) or more");
        Require(MinimumPasswordLength >= PasswordLengthFloor, nameof(MinimumPasswordLength), $"at least {PasswordLengthFloor}");
        Require(MaxFailedSignIns >= 1, nameof(MaxFailedSignIns), "at least 1");
        Require(LockoutMinutes >= 1, nameof(LockoutMinutes), "at least 1");
    }

    private static void Require(bool valid, string name, string rule)
    {
        if (!valid)
        {
            throw new InvalidOperationException($"{SectionName}:{name} must be {rule}.");
        }
    }
}
