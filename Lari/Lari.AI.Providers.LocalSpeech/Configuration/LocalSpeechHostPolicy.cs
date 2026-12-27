namespace Lari.AI.Providers.LocalSpeech.Configuration;

/// <summary>
/// Operator policy for the voice-realtime service, read from <c>Lari:Providers:LocalSpeech</c> in host configuration.
/// The service is only ever reached on a loopback or private address: a listed name that resolves to anything else is
/// refused when connecting. A tenant cannot widen the policy through module parameters.
/// </summary>
public sealed class LocalSpeechHostPolicy
{
    /// <summary>Host configuration section of the policy.</summary>
    public const string ConfigurationSection = "Lari:Providers:LocalSpeech";

    /// <summary>Hosts accepted when the operator lists none: loopback and <c>voice-realtime</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["localhost", "127.0.0.1", "::1", "voice-realtime"];

    /// <summary>Exact host names or private IP addresses a base URL may use.</summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;

    /// <summary>File holding the bearer token of the service; no token is sent when this is empty.</summary>
    public string? TokenFile { get; set; }
}
