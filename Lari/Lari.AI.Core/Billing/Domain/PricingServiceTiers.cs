using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The service tiers a provider can serve a call in (Bedrock Converse <c>serviceTier</c>), and how the tier a provider
/// resolved is read from a response. <c>default</c> is the standard rate.
/// </summary>
public static class PricingServiceTiers
{
    /// <summary>The standard tier, priced by the entry's own prices.</summary>
    public const string Default = "default";
    /// <summary>The priority tier.</summary>
    public const string Priority = "priority";
    /// <summary>The flex tier.</summary>
    public const string Flex = "flex";
    /// <summary>The reserved tier.</summary>
    public const string Reserved = "reserved";

    /// <summary>
    /// The key of the response (or update) <c>AdditionalProperties</c> note that carries the tier the provider actually
    /// served the call in. Bedrock writes it; a provider that does not tier leaves it out, which means the default tier.
    /// </summary>
    public const string NoteKey = "lari.bedrock.service_tier";

    /// <summary>Every tier a catalog price row may name.</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Default, Priority, Flex, Reserved
    };

    /// <summary>The lower-case tier name; a null, empty or <c>standard</c> tier is <see cref="Default"/>.</summary>
    public static string Normalize(string? tier)
    {
        var value = tier?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(value) || value == "standard" ? Default : value;
    }

    /// <summary>The resolved tier from a note dictionary, or <c>null</c> when the provider reported none.</summary>
    public static string? Read(AdditionalPropertiesDictionary? notes)
        => notes is not null && notes.TryGetValue(NoteKey, out var value) && value is string text && !string.IsNullOrWhiteSpace(text)
            ? Normalize(text)
            : null;
}
