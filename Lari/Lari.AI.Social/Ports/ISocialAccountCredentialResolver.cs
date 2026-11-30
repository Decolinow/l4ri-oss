using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Ports;

/// <summary>
/// Resolves a tenant/account-scoped access token only inside a social
/// adapter. Application code receives only <see cref="SocialAccountReference"/>.
/// </summary>
public interface ISocialAccountCredentialResolver
{
    /// <summary>Resolves the credential of one tenant account.</summary>
    /// <param name="tenantId">The owning tenant.</param>
    /// <param name="network">The network id.</param>
    /// <param name="accountId">The social account id.</param>
    /// <param name="cancellationToken">Token to cancel the lookup.</param>
    /// <returns>The credential, or <c>null</c> when the account does not exist for the tenant.</returns>
    Task<SocialAccountCredential?> ResolveAsync(
        string tenantId,
        string network,
        string accountId,
        CancellationToken cancellationToken = default);
}
