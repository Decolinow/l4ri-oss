using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.DataProtection;

namespace Lari.AI.Api.Security;

/// <summary>
/// Seals the host access token of the user media store with ASP.NET data protection, so the token is authenticated and encrypted with
/// the host's key ring (shared by every replica when the host persists its keys, as the reference host does). The payload names the
/// tenant, owner, media id, disposition and deadline; a token from another purpose or another key ring does not open.
/// </summary>
public sealed class DataProtectionUserMediaTokenProtector : IUserMediaTokenProtector
{
    private const string Purpose = "Lari.AI.UserMedia.AccessToken.v1";

    private readonly IDataProtector _protector;

    /// <summary>Creates the protector over the host's data protection provider.</summary>
    public DataProtectionUserMediaTokenProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _protector = provider.CreateProtector(Purpose);
    }

    /// <inheritdoc />
    public string Protect(UserMediaTokenPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return _protector.Protect(JsonSerializer.Serialize(payload));
    }

    /// <inheritdoc />
    public UserMediaTokenPayload? Unprotect(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<UserMediaTokenPayload>(_protector.Unprotect(token));
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
