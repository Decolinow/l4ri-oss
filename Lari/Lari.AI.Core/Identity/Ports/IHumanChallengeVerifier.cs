namespace Lari.AI.Core.Identity.Ports;

/// <summary>
/// Checks that a person, not a script, made a request. A host registers one only when a provider is configured; without one no
/// challenge is asked for.
/// </summary>
public interface IHumanChallengeVerifier
{
    /// <summary>Provider the client renders, for example <c>turnstile</c>.</summary>
    string Provider { get; }

    /// <summary>Public key the client renders the challenge with.</summary>
    string SiteKey { get; }

    /// <summary>Failed sign-ins of one identifier after which the challenge is asked for.</summary>
    int AfterFailures { get; }

    /// <summary>Whether the provider accepts the answer. <see langword="false"/> also when the provider cannot be reached.</summary>
    ValueTask<bool> VerifyAsync(string response, string? remoteIp, CancellationToken cancellationToken = default);
}
