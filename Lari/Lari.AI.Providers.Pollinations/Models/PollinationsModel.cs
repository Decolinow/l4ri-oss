using Lari.AI.Core.Providers.Domain;

namespace Lari.AI.Providers.Pollinations.Models;

/// <summary>Capabilities a Pollinations model declares, combined from the model-discovery endpoints. A flags enumeration.</summary>
[Flags]
public enum PollinationsModelCapability
{
    /// <summary>No capability known.</summary>
    None = 0,
    /// <summary>Chat / text completion.</summary>
    Text = 1,
    /// <summary>Accepts image input.</summary>
    Vision = 2,
    /// <summary>Generates images.</summary>
    ImageGeneration = 4,
    /// <summary>Edits images.</summary>
    ImageEditing = 8,
    /// <summary>Generates video.</summary>
    VideoGeneration = 16,
    /// <summary>Generates video from an image.</summary>
    ImageToVideo = 32,
    /// <summary>Generates audio (speech or music).</summary>
    AudioGeneration = 64,
    /// <summary>Text-to-speech.</summary>
    TextToSpeech = 128,
    /// <summary>Speech-to-text transcription.</summary>
    SpeechToText = 256,
    /// <summary>Produces embeddings.</summary>
    Embeddings = 512,
    /// <summary>Supports tool (function) calling.</summary>
    Tools = 1024,
    /// <summary>Supports streaming responses.</summary>
    Streaming = 2048
}

/// <summary>A model entry merged from the Pollinations discovery endpoints.</summary>
/// <param name="Id">Model id used in requests.</param>
/// <param name="Name">Display name; falls back to the id.</param>
/// <param name="Provider">Owner or upstream provider when reported, otherwise <see langword="null"/>.</param>
/// <param name="Capabilities">Declared capabilities.</param>
/// <param name="SupportedEndpoints">Endpoint or modality names reported for the model, or <see langword="null"/>.</param>
/// <param name="PricePer1MInput">Input price as reported by the catalog (<see langword="null"/> when none; used with the Pricing provider as USD per million tokens).</param>
/// <param name="PricePer1MOutput">Output price as reported by the catalog (<see langword="null"/> when none).</param>
public sealed record PollinationsModel(
    string Id,
    string Name,
    string? Provider,
    PollinationsModelCapability Capabilities,
    IReadOnlyList<string>? SupportedEndpoints = null,
    decimal? PricePer1MInput = null,
    decimal? PricePer1MOutput = null)
{
    private const PollinationsModelCapability MediaCapabilities =
        PollinationsModelCapability.ImageGeneration | PollinationsModelCapability.ImageEditing
        | PollinationsModelCapability.VideoGeneration | PollinationsModelCapability.ImageToVideo
        | PollinationsModelCapability.AudioGeneration | PollinationsModelCapability.TextToSpeech
        | PollinationsModelCapability.SpeechToText | PollinationsModelCapability.Embeddings;

    /// <summary>
    /// The kinds this model serves (the price-catalog vocabulary). A model that declares text, or that declares no media
    /// capability at all (an entry of the OpenAI-compatible <c>v1/models</c> list), is <c>chat</c>.
    /// </summary>
    public IReadOnlyList<string> Kinds()
    {
        var kinds = new List<string>();
        if (Capabilities.HasFlag(PollinationsModelCapability.Text) || (Capabilities & MediaCapabilities) == 0)
        {
            kinds.Add("chat");
        }

        if ((Capabilities & (PollinationsModelCapability.ImageGeneration | PollinationsModelCapability.ImageEditing)) != 0)
        {
            kinds.Add("image");
        }

        if ((Capabilities & (PollinationsModelCapability.VideoGeneration | PollinationsModelCapability.ImageToVideo)) != 0)
        {
            kinds.Add("video");
        }

        if ((Capabilities & (PollinationsModelCapability.TextToSpeech | PollinationsModelCapability.AudioGeneration)) != 0)
        {
            kinds.Add(Capabilities.HasFlag(PollinationsModelCapability.TextToSpeech)
                || !Id.Contains("music", StringComparison.OrdinalIgnoreCase) ? "speech" : "music");
        }

        if (Capabilities.HasFlag(PollinationsModelCapability.SpeechToText))
        {
            kinds.Add("transcription");
        }

        if (Capabilities.HasFlag(PollinationsModelCapability.Embeddings))
        {
            kinds.Add("embedding");
        }

        return kinds;
    }

    /// <summary>Converts the entry to the provider-neutral model description, carrying the supported endpoints as supported parameters.</summary>
    /// <param name="kind">Model kind to report (default <c>chat</c>); it is not validated against <see cref="Kinds"/>.</param>
    public LariModelInfo ToLariModelInfo(string kind = "chat")
        => new(
            Id,
            Name,
            Provider,
            SupportedParameters: SupportedEndpoints,
            Kind: kind);
}
