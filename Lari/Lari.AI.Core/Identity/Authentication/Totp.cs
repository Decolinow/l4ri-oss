namespace Lari.AI.Core.Identity.Authentication;

/// <summary>Time-based one-time passwords as in RFC 6238: HMAC-SHA1, 6 digits, 30-second steps.</summary>
public static class Totp
{
    private const int SecretByteLength = 20;
    private const int Digits = 6;
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(30);

    /// <summary>Generates a random 160-bit secret, Base32-encoded.</summary>
    public static string GenerateSecret()
        => Base32Encode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(SecretByteLength));

    /// <summary>
    /// Builds the <c>otpauth://totp</c> URI that authenticator apps import (6 digits, 30-second period).
    /// </summary>
    public static string BuildOtpAuthUri(string secret, string accountName, string issuer)
        => "otpauth://totp/"
            + Uri.EscapeDataString(issuer) + ":" + Uri.EscapeDataString(accountName)
            + "?secret=" + secret
            + "&issuer=" + Uri.EscapeDataString(issuer)
            + "&digits=" + Digits
            + "&period=" + (int)Step.TotalSeconds;

    /// <summary>
    /// Returns whether <paramref name="code"/> is the current code for <paramref name="secret"/>, accepting one step before and after for clock drift. <paramref name="at"/> defaults to now (UTC). A code that is not exactly 6 digits is rejected.
    /// </summary>
    public static bool ValidateCode(string secret, string code, DateTimeOffset? at = null)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length != Digits || !code.All(char.IsDigit))
        {
            return false;
        }

        var now = at ?? DateTimeOffset.UtcNow;
        for (var drift = -1; drift <= 1; drift++)
        {
            if (ComputeCode(secret, now.Add(Step * drift)) == code)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the 6-digit code of <paramref name="secret"/> for the step that contains <paramref name="at"/>.
    /// </summary>
    public static string ComputeCode(string secret, DateTimeOffset at)
    {
        var counter = (long)(at.ToUnixTimeSeconds() / Step.TotalSeconds);
        var counterBytes = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(counterBytes);
        }

        var hash = System.Security.Cryptography.HMACSHA1.HashData(Base32Decode(secret), counterBytes);
        var offset = hash[^1] & 0x0F;
        var binaryCode =
            ((hash[offset] & 0x7F) << 24)
            | ((hash[offset + 1] & 0xFF) << 16)
            | ((hash[offset + 2] & 0xFF) << 8)
            | (hash[offset + 3] & 0xFF);

        return (binaryCode % (int)Math.Pow(10, Digits)).ToString().PadLeft(Digits, '0');
    }

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private static string Base32Encode(byte[] data)
    {
        var result = new System.Text.StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bitsLeft = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                result.Append(Base32Alphabet[(buffer >> bitsLeft) & 0x1F]);
            }
        }

        if (bitsLeft > 0)
        {
            result.Append(Base32Alphabet[(buffer << (5 - bitsLeft)) & 0x1F]);
        }

        return result.ToString();
    }

    private static byte[] Base32Decode(string base32)
    {
        var normalized = base32.Trim().TrimEnd('=').ToUpperInvariant();
        var bytes = new System.Collections.Generic.List<byte>(normalized.Length * 5 / 8);
        var buffer = 0;
        var bitsLeft = 0;
        foreach (var c in normalized)
        {
            var index = Base32Alphabet.IndexOf(c);
            if (index < 0)
            {
                continue;
            }

            buffer = (buffer << 5) | index;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                bytes.Add((byte)((buffer >> bitsLeft) & 0xFF));
            }
        }

        return bytes.ToArray();
    }
}
