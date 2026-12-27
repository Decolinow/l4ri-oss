using Lari.AI.Core.Identity.OAuthServer;

namespace Lari.AI.Channels.Alexa;

/// <summary>Accepts the tokens of account linking. Without an authorization server every token is refused.</summary>
internal sealed class OAuthAlexaAccessTokens(IOAuthAccessTokenValidator? tokens = null) : IAlexaAccessTokenValidator
{
    public async ValueTask<AlexaGrant?> ValidateAsync(string accessToken, CancellationToken cancellationToken = default)
        => tokens is not null
            && await tokens.ValidateAsync(accessToken, AlexaRequestVerifier.VoiceScope, cancellationToken) is { } principal
                ? new(principal.TenantId, principal.GrantId.ToString(), principal.Scope.Split(' '))
                : null;
}
