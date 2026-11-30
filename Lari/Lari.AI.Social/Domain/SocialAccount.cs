namespace Lari.AI.Social.Domain;

/// <summary>
/// A safe, provider-agnostic reference to the account selected for a publish.
/// It intentionally contains no access token or secret material.
/// </summary>
public sealed record SocialAccountReference(
    string AccountId,
    string Network,
    string ExternalAccountId,
    bool IsAuthorized,
    DateTimeOffset? AuthorizationExpiresAt = null,
    string? FailureReason = null);

/// <summary>
/// Short-lived provider credential resolved for one publish/status call. It
/// must never be persisted, logged or returned by an HTTP controller.
/// </summary>
public sealed record SocialAccountCredential(
    SocialAccountReference Account,
    string AccessToken);
