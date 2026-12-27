namespace Lari.AI.Channels.Alexa;

/// <summary>What a linked-account token grants.</summary>
/// <param name="TenantId">Tenant of the link.</param>
/// <param name="LinkId">Stable id of the account link.</param>
/// <param name="Scopes">Scopes of the token.</param>
public sealed record AlexaGrant(string TenantId, string LinkId, IReadOnlyList<string> Scopes);

/// <summary>Validates the account-linking token Alexa sends.</summary>
public interface IAlexaAccessTokenValidator
{
    /// <summary>The grant of a valid, unexpired and unrevoked token; otherwise null.</summary>
    ValueTask<AlexaGrant?> ValidateAsync(string accessToken, CancellationToken cancellationToken = default);
}

/// <summary>A person whose voice is linked to a platform user.</summary>
/// <param name="UserId">The platform user the run belongs to.</param>
/// <param name="PermissionCeiling">The most the voice runs of this person may use; empty allows no permission, null does not narrow.</param>
public sealed record AlexaSpeaker(string UserId, IReadOnlyList<string>? PermissionCeiling);

/// <summary>Maps an Alexa voice id to a platform user.</summary>
public interface IAlexaSpeakerResolver
{
    /// <summary>The linked person, or null for a voice that is treated as a visitor.</summary>
    ValueTask<AlexaSpeaker?> ResolveAsync(AlexaGrant grant, string personId, CancellationToken cancellationToken = default);
}
