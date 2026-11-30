namespace Lari.AI.Core.Memory.Domain;

/// <summary>Whether the tenant turns the memory graph extraction on or off, or leaves it to the host.</summary>
public enum MemoryGraphExtractionSwitch
{
    /// <summary>Follow the host (<c>Memory:Graph:Enabled</c>): no override.</summary>
    Inherit,

    /// <summary>Extract this tenant's memories, only when the host has the graph enabled.</summary>
    On,

    /// <summary>Do not extract this tenant's memories, whatever the host says.</summary>
    Off
}

/// <summary>How many of the extracted items the second model call checks against the memory text.</summary>
public enum MemoryGraphVerificationMode
{
    /// <summary>The verification pass does not run.</summary>
    Off,
    /// <summary>The verification pass checks the extracted relations.</summary>
    Relations,
    /// <summary>The verification pass checks every extracted item.</summary>
    All
}

/// <summary>
/// The tenant's choices for the memory graph extraction, kept in the tenant memory policy
/// (<see cref="MemoryGovernancePolicy.GraphExtraction"/>). Every field is optional: an unset field falls back to the host default
/// (<c>Memory:Graph:*</c>), and an unset provider falls back to the tenant's default chat provider. The host switch
/// <c>Memory:Graph:Enabled</c> stays the master switch: a policy cannot turn on a feature the host did not enable.
/// </summary>
/// <param name="Enabled">Tri-state override of the extraction for the tenant.</param>
/// <param name="Provider">The chat provider module (canonical module name) used by the extraction; null follows the host.</param>
/// <param name="Model">The model id passed to the provider; null is the provider's default model.</param>
/// <param name="VerificationProvider">The provider of the verification pass; null follows the host, then the extraction provider.</param>
/// <param name="VerificationModel">The model of the verification pass; null is the provider's default model.</param>
/// <param name="VerificationMode">Overrides how much the verification pass checks; null follows the host.</param>
/// <param name="MinConfidence">Overrides the confidence below which a fact is dropped (0 to 1); null follows the host.</param>
public sealed record MemoryGraphExtractionPolicy(
    MemoryGraphExtractionSwitch Enabled = MemoryGraphExtractionSwitch.Inherit,
    string? Provider = null,
    string? Model = null,
    string? VerificationProvider = null,
    string? VerificationModel = null,
    MemoryGraphVerificationMode? VerificationMode = null,
    double? MinConfidence = null)
{
    /// <summary>Longest provider or model name, in characters.</summary>
    public const int MaxNameLength = 200;

    /// <summary>A policy that overrides nothing.</summary>
    public static MemoryGraphExtractionPolicy Inherit { get; } = new();

    /// <summary>True when no field overrides the host.</summary>
    public bool IsDefault
        => Enabled == MemoryGraphExtractionSwitch.Inherit
           && string.IsNullOrWhiteSpace(Provider)
           && string.IsNullOrWhiteSpace(Model)
           && string.IsNullOrWhiteSpace(VerificationProvider)
           && string.IsNullOrWhiteSpace(VerificationModel)
           && VerificationMode is null
           && MinConfidence is null;
}
