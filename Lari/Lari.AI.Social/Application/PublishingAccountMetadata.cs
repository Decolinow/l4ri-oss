using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;

namespace Lari.AI.Social.Application;

/// <summary>Reads the account-selection entries of <c>PublishableContent.PlatformMetadata</c> and resolves the selected account credential.</summary>
public static class PublishingAccountMetadata
{
    /// <summary>Reads the selected social account id (see <see cref="PlatformMetadataReader.GetAccountId"/>).</summary>
    /// <param name="content">The content whose metadata is read.</param>
    /// <param name="accountId">The selected account id; empty when none is selected or the value is blank.</param>
    /// <returns><c>true</c> when a non-blank account id is selected.</returns>
    public static bool TryGetSelectedAccount(PublishableContent content, out string accountId)
    {
        accountId = PlatformMetadataReader.GetAccountId(content.PlatformMetadata) ?? string.Empty;
        return accountId.Length > 0;
    }

    /// <summary>Reads the platform account identifier from the <c>externalAccountId</c> metadata entry.</summary>
    /// <param name="content">The content whose metadata is read.</param>
    /// <returns>The trimmed value, or <c>null</c> when the entry is absent or blank.</returns>
    public static string? GetExternalAccountId(PublishableContent content)
        => content.PlatformMetadata is not null
            && content.PlatformMetadata.TryGetValue(PlatformMetadataKeys.ExternalAccountId, out var value)
            && !string.IsNullOrWhiteSpace(value)
                ? value.Trim()
                : null;

    /// <summary>Resolves the credential of the selected social account, if any.</summary>
    /// <param name="resolver">The credential resolver; may be <c>null</c> when the host has none.</param>
    /// <param name="tenantId">The tenant that owns the account; a blank value yields <c>null</c>.</param>
    /// <param name="network">The network id passed to the resolver.</param>
    /// <param name="metadata">The platform metadata holding the selected account id.</param>
    /// <param name="cancellationToken">Token to cancel the lookup.</param>
    /// <returns>The resolved credential, or <c>null</c> when no account is selected, there is no resolver or tenant, or the resolver finds none.</returns>
    public static async Task<SocialAccountCredential?> ResolveSelectedCredentialAsync(
        ISocialAccountCredentialResolver? resolver,
        string? tenantId,
        string network,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        var accountId = PlatformMetadataReader.GetAccountId(metadata);
        if (accountId is null
            || resolver is null
            || string.IsNullOrWhiteSpace(tenantId))
        {
            return null;
        }

        return await resolver.ResolveAsync(
            tenantId, network, accountId, cancellationToken).ConfigureAwait(false);
    }
}
