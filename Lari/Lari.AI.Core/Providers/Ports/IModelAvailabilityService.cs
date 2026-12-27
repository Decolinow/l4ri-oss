namespace Lari.AI.Core.Providers.Ports;

/// <summary>What a probe found out about a model.</summary>
public enum ModelAvailabilityStatus
{
    /// <summary>The provider answered a minimal request for the model.</summary>
    Available = 0,

    /// <summary>The provider refused the model as unknown or not offered to this account, and will keep refusing it.</summary>
    Unavailable = 1,

    /// <summary>The probe could not tell (no key, network error, rate limit); nothing is concluded about the model.</summary>
    Unknown = 2
}

/// <summary>The outcome of checking one model.</summary>
/// <param name="Status">What the check found.</param>
/// <param name="Reason">A short explanation for the person who picked the model; null when the model is available or unknown.</param>
public sealed record ModelAvailability(ModelAvailabilityStatus Status, string? Reason = null);

/// <summary>
/// Tells whether a model a catalog lists can really be called. A catalog can list a model that a call then refuses (for example
/// one that is no longer offered to new accounts), so the answer comes from a minimal real request, remembered for a while.
/// </summary>
public interface IModelAvailabilityService
{
    /// <summary>Sends a minimal request to the model unless a recent answer is remembered, and returns what it found.</summary>
    Task<ModelAvailability> CheckAsync(string tenantId, string? clientName, string modelId, CancellationToken cancellationToken = default);

    /// <summary>The remembered answer for the model, or null when there is none. Never sends a request.</summary>
    ModelAvailability? GetKnown(string tenantId, string? clientName, string modelId);
}
