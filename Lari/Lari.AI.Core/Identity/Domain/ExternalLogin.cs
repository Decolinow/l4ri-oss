namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// A link between an account and an identity at an external provider.
/// </summary>
/// <param name="Provider">Provider name, for example Google or GitHub.</param>
/// <param name="Subject">The user's stable identifier at the provider.</param>
/// <param name="LinkedAt">When the link was made.</param>
public sealed record ExternalLogin(
    string Provider,
    string Subject,
    DateTimeOffset LinkedAt);
