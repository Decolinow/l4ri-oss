using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>Creates a provider-managed voice clone from a consented reference recording.</summary>
public interface IVoiceCloningClient
{
    /// <summary>Creates a voice clone from the reference recording in the request.</summary>
    Task<VoiceCloningResult> CloneAsync(VoiceCloningRequest request, CancellationToken cancellationToken = default);

    /// <summary>Lists the voice profiles of the provider.</summary>
    Task<IReadOnlyList<VoiceProfileLibraryEntry>> ListProfilesAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the reference audio of a voice profile.</summary>
    Task<VoiceProfileReferenceAudio> GetReferenceAudioAsync(
        string voiceProfileId, CancellationToken cancellationToken = default);
}

/// <summary>Provider-specific factory for <see cref="IVoiceCloningClient"/>.</summary>
public interface IVoiceCloningClientFactory
{
    /// <summary>Name of the provider module the factory serves.</summary>
    string ModuleName { get; }

    /// <summary>Creates a client from the module configuration (setting name to value).</summary>
    IVoiceCloningClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config);
}
