namespace Lari.AI.Core.Generation.Domain;

/// <summary>
/// Asks a provider to design a synthetic voice from a text description. The provider returns previews first;
/// the voice is created (<see cref="VoiceCreationRequest"/>) only after a human picked one. There is deliberately
/// no reference-audio field: cloning a real voice is outside this contract.
/// </summary>
/// <param name="Description">Text description of the voice to design.</param>
/// <param name="ModelId">Provider model to use; the provider default when null.</param>
/// <param name="PreviewText">Text the previews speak. Ignored when <paramref name="AutoGenerateText"/> is set.</param>
/// <param name="OutputFormat">Provider-defined audio format of the previews.</param>
/// <param name="Loudness">Provider-defined loudness setting.</param>
/// <param name="GuidanceScale">Provider-defined strength of the description guidance.</param>
/// <param name="Seed">Seed for reproducible previews, when the provider supports one.</param>
/// <param name="AutoGenerateText">Lets the provider write the preview text.</param>
/// <param name="Labels">Provider-specific labels attached to the designed voice.</param>
public sealed record VoiceDesignRequest(
    string Description,
    string? ModelId = null,
    string? PreviewText = null,
    string? OutputFormat = null,
    double? Loudness = null,
    double? GuidanceScale = null,
    int? Seed = null,
    bool AutoGenerateText = false,
    IReadOnlyDictionary<string, string>? Labels = null);

/// <summary>One audio preview of a designed voice.</summary>
/// <param name="GeneratedVoiceId">The provider's identifier of the previewed voice, passed back to create it.</param>
/// <param name="Audio">The preview audio.</param>
/// <param name="ContentType">The media type of the audio.</param>
/// <param name="DurationSeconds">The preview duration.</param>
/// <param name="Language">The language of the preview, when the provider reports it.</param>
public sealed record VoiceDesignPreview(
    string GeneratedVoiceId,
    byte[] Audio,
    string ContentType,
    double DurationSeconds,
    string? Language);

/// <summary>The previews returned for one design request. Nothing is stored by the provider call that produced it.</summary>
public sealed record VoiceDesignResult(
    IReadOnlyList<VoiceDesignPreview> Previews,
    string PreviewText,
    string ProviderName,
    string? ModelId = null);

/// <summary>Creates the voice of one chosen preview.</summary>
/// <param name="Name">The name of the new voice.</param>
/// <param name="Description">The description of the new voice.</param>
/// <param name="GeneratedVoiceId">The <see cref="VoiceDesignPreview.GeneratedVoiceId"/> the human picked.</param>
/// <param name="Labels">Provider-specific labels attached to the voice.</param>
public sealed record VoiceCreationRequest(
    string Name,
    string Description,
    string GeneratedVoiceId,
    IReadOnlyDictionary<string, string>? Labels = null);

/// <summary>A created voice. <see cref="ExternalVoiceId"/> is usable as a <see cref="SpeechSynthesisRequest.VoiceProfileId"/>.</summary>
public sealed record VoiceCreationResult(
    string ExternalVoiceId,
    string? Name,
    string? PreviewUrl,
    string ProviderName);
