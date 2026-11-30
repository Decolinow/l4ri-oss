using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Ports;

/// <summary>
/// Resolves a tenant-scoped publishing account without exposing credentials to
/// application or to a provider adapter. Implementations may bridge to a social
/// account registry or another social-account bounded context.
/// </summary>
public interface ISocialAccountResolver
{
    /// <summary>Resolves one tenant account to a credential-free reference.</summary>
    /// <param name="tenantId">The owning tenant.</param>
    /// <param name="network">The network id.</param>
    /// <param name="accountId">The social account id.</param>
    /// <param name="cancellationToken">Token to cancel the lookup.</param>
    /// <returns>The account reference, or <c>null</c> when the account does not exist for the tenant.</returns>
    Task<SocialAccountReference?> ResolveAsync(
        string tenantId,
        string network,
        string accountId,
        CancellationToken cancellationToken = default);
}
