namespace Lari.AI.Core.Voice.Domain;

/// <summary>
/// Which provider modules do the voice work of a tenant. Both default to the local engine, which runs on the installation's own
/// CPU: audio leaves the server only when an administrator names another module. A failing local engine is never replaced by
/// another one on its own.
/// </summary>
public sealed record VoiceEngineOptions
{
    /// <summary>Module name of the local speech engine.</summary>
    public const string LocalModuleName = "local-speech";

    /// <summary>The module that transcribes.</summary>
    public string TranscriptionModule { get; init; } = LocalModuleName;

    /// <summary>The module that synthesizes speech.</summary>
    public string SpeechModule { get; init; } = LocalModuleName;
}
