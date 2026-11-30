using Google.Apis.Auth.OAuth2;

namespace Lari.AI.Providers.Google.Media;

/// <summary>Supplies the OAuth access token used to call Google APIs.</summary>
public interface IGoogleAccessTokenProvider
{
    /// <summary>Returns a current access token for the <c>cloud-platform</c> scope.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The access token.</returns>
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}

/// <summary>Access tokens from the application default credentials (scope <c>cloud-platform</c>); the credential is resolved lazily on first use and cached for the life of the instance.</summary>
public sealed class GoogleAccessTokenProvider : IGoogleAccessTokenProvider
{
    private readonly Lazy<GoogleCredential> _credential = new(() =>
        GoogleCredential.GetApplicationDefault()
            .CreateScoped("https://www.googleapis.com/auth/cloud-platform"));

    /// <inheritdoc/>
    /// <remarks>The credential refreshes the token as needed. An already cancelled <paramref name="cancellationToken"/> throws <see cref="OperationCanceledException"/> before the credential is resolved; the token is also passed to the refresh call.</remarks>
    public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _credential.Value.UnderlyingCredential.GetAccessTokenForRequestAsync(cancellationToken: cancellationToken);
    }
}
