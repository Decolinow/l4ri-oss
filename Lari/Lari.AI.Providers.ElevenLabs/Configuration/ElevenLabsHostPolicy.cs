namespace Lari.AI.Providers.ElevenLabs.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:ElevenLabs</c>). A tenant cannot widen
/// them through module parameters: the tenant <c>AllowedBaseHosts</c> value can only narrow the list.
/// </summary>
public sealed class ElevenLabsHostPolicy
{
    /// <summary>Host configuration section of the operator rules, <c>Lari:Providers:ElevenLabs</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:ElevenLabs";

    /// <summary>
    /// Hosts a base URL may use (exact name or subdomain). A host that must use a gateway adds it here. An IP literal,
    /// <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = ElevenLabsOptions.DefaultAllowedBaseHosts;
}
