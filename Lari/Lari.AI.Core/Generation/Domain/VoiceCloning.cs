namespace Lari.AI.Core.Generation.Domain;

/// <summary>Creates a provider-managed voice profile from a consented reference recording.</summary>
public sealed record VoiceCloningRequest(
    string Name,
    byte[] ReferenceAudio,
    string ReferenceAudioContentType,
    string ReferenceAudioFileName,
    string? ReferenceText = null,
    string? Language = null,
    string? Instructions = null,
    int? Seed = null);

/// <summary>The provider-managed identifier of a cloned voice.</summary>
public sealed record VoiceCloningResult(
    string VoiceProfileId,
    string? Name,
    string ProviderName,
    string? ModelId = null);

/// <summary>A saved provider-managed voice that can be imported into a tenant's reviewed voice library.</summary>
public sealed record VoiceProfileLibraryEntry(
    string VoiceProfileId,
    string Name,
    string Kind,
    string? Language = null,
    string? ReferenceText = null,
    string? Instructions = null,
    string? ModelId = null);

/// <summary>The reference recording associated with a provider-managed voice profile.</summary>
public sealed record VoiceProfileReferenceAudio(byte[] Content, string ContentType);
