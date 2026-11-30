namespace Lari.AI.Core.Generation.Domain;

/// <summary>
/// A text-to-speech request. <see cref="VoiceProfileId"/> is an opaque,
/// provider-scoped identifier (e.g. a saved voice/character voice profile);
/// its meaning is resolved by whichever provider the tenant has configured,
/// never interpreted by callers.
/// </summary>
/// <param name="Text">The text to speak.</param>
/// <param name="VoiceProfileId">Opaque provider-scoped voice identifier.</param>
/// <param name="ModelId">Provider model to use; the provider default when null.</param>
/// <param name="OutputFormat">Provider-defined output format name (for example a codec and sample rate); the provider default when null.</param>
/// <param name="LanguageCode">ISO 639-1 language code (<c>pt</c>, not <c>pt-BR</c>); the provider default when null.</param>
/// <param name="Settings">Provider-specific voice settings. The values are interpreted by the provider only.</param>
/// <param name="ZeroRetention">Asks the provider not to retain the text or audio, when it supports that.</param>
public sealed record SpeechSynthesisRequest(
    string Text,
    string? VoiceProfileId = null,
    string? ModelId = null,
    string? OutputFormat = null,
    string? LanguageCode = null,
    IReadOnlyDictionary<string, string>? Settings = null,
    bool? ZeroRetention = null);

/// <summary>
/// The outcome of one speech synthesis call. <see cref="Content"/> is the preferred output: a provider that
/// returns audio bytes sets <see cref="StorageKey"/> to <see cref="string.Empty"/>. <see cref="StorageKey"/>
/// never holds a data URI.
/// </summary>
/// <param name="StorageKey">A provider-facing storage reference, or an empty string when <paramref name="Content"/> carries the audio.</param>
/// <param name="ContentType">The media type of the audio.</param>
/// <param name="ProviderName">The provider that produced the audio.</param>
/// <param name="ModelId">The model that produced the audio.</param>
/// <param name="Content">The audio bytes.</param>
/// <param name="SourceUri">A short-lived provider URL of the audio, when the provider returns one.</param>
/// <param name="ProviderRequestId">The provider's identifier of the call, for support and reconciliation.</param>
/// <param name="DurationSeconds">The audio duration in whole seconds, when known.</param>
/// <param name="Usage">Metered usage the provider reported, when its response carries any.</param>
public sealed record SpeechSynthesisResult(
    string StorageKey,
    string ContentType,
    string ProviderName,
    string? ModelId = null,
    byte[]? Content = null,
    string? SourceUri = null,
    string? ProviderRequestId = null,
    int? DurationSeconds = null,
    GenerationUsage? Usage = null);
