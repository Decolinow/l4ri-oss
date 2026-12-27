using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Infrastructure;

/// <summary>
/// <see cref="IUserMediaTokenProtector"/> that signs the payload with HMAC-SHA256 over a key the host supplies. Every replica must
/// use the same key. The web host uses ASP.NET data protection instead; this one is for hosts without it and for tests.
/// The payload is signed, not encrypted: it holds ids, not content.
/// </summary>
public sealed class HmacUserMediaTokenProtector : IUserMediaTokenProtector
{
    private readonly byte[] _key;

    /// <summary>Creates the protector. The key must be at least 16 bytes.</summary>
    public HmacUserMediaTokenProtector(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < 16)
        {
            throw new ArgumentException("The signing key must be at least 16 bytes.", nameof(key));
        }

        _key = (byte[])key.Clone();
    }

    /// <inheritdoc />
    public string Protect(UserMediaTokenPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        return Encode(body) + "." + Encode(HMACSHA256.HashData(_key, body));
    }

    /// <inheritdoc />
    public UserMediaTokenPayload? Unprotect(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var parts = token.Split('.');
        if (parts.Length != 2 || Decode(parts[0]) is not { } body || Decode(parts[1]) is not { } signature)
        {
            return null;
        }

        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_key, body), signature))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<UserMediaTokenPayload>(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? Decode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - padded.Length % 4) % 4), '=');
        try
        {
            return Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
