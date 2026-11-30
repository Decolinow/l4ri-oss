using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Identity.Authentication;

/// <summary>
/// Derives a password verifier. Exposed as a seam so the login path can be
/// verified to always perform the same key-derivation work.
/// </summary>
public interface IPasswordHasher
{
    /// <summary>Derives the hash of the password with the salt and the number of iterations.</summary>
    byte[] Hash(string password, byte[] salt, int iterations);
}

/// <summary>
/// PBKDF2-SHA256 password hashing used for every local account.
/// </summary>
public sealed class Pbkdf2PasswordHasher : IPasswordHasher
{
    /// <summary>The shared instance.</summary>
    public static readonly Pbkdf2PasswordHasher Instance = new();

    /// <inheritdoc />
    public byte[] Hash(string password, byte[] salt, int iterations)
        => Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            32);
}
