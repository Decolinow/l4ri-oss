using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Providers.Google.Media;

/// <summary>
/// Access tokens for a service account key saved by the tenant. Only the account email and the private key are read from the file:
/// the token always comes from Google's own token endpoint, whatever address the file names, and other credential types are refused.
/// </summary>
internal sealed class GoogleServiceAccountTokenProvider : IGoogleAccessTokenProvider
{
    public const string ParameterName = "ServiceAccountKey";

    private readonly ServiceAccountCredential _credential;

    private GoogleServiceAccountTokenProvider(ServiceAccountCredential credential) => _credential = credential;

    public static GoogleServiceAccountTokenProvider Create(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() == "service_account"
                && root.GetProperty("client_email").GetString() is { Length: > 0 } email
                && root.GetProperty("private_key").GetString() is { Length: > 0 } privateKey)
            {
                var initializer = new ServiceAccountCredential.Initializer(email)
                {
                    Scopes = ["https://www.googleapis.com/auth/cloud-platform"]
                }.FromPrivateKey(privateKey);
                return new(new ServiceAccountCredential(initializer));
            }
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException
            or System.Security.Cryptography.CryptographicException)
        {
            // The parser's message can quote the key, so it is not carried over.
        }

        throw new LariException(
            LariErrorCategory.InvalidRequest,
            $"The google-media '{ParameterName}' is not a service account key file (JSON) from Google Cloud.");
    }

    public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _credential.GetAccessTokenForRequestAsync(cancellationToken: cancellationToken);
    }
}
