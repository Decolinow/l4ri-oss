namespace Lari.AI.Core.Generation.Domain;

/// <summary>
/// An image or video plus speech (audio, or a script with a voice) in, a lip-synced video out. Exactly one visual source and
/// exactly one speech source must be set; <see cref="TalkingAvatarGenerationRequestValidator"/> checks that.
/// </summary>
/// <param name="Image">The portrait bytes; needs <paramref name="ImageContentType"/>.</param>
/// <param name="ImageContentType">The media type of <paramref name="Image"/>.</param>
/// <param name="ImageUri">Alternative to <paramref name="Image"/>: an absolute https URL of the portrait.</param>
/// <param name="Audio">The speech audio bytes; needs <paramref name="AudioContentType"/>.</param>
/// <param name="AudioContentType">The media type of <paramref name="Audio"/>.</param>
/// <param name="AudioUri">Alternative to <paramref name="Audio"/>: an absolute https URL of the speech audio.</param>
/// <param name="ScriptText">Alternative to audio: text the provider speaks with <paramref name="VoiceProfileId"/>.</param>
/// <param name="VoiceProfileId">Opaque provider-scoped voice identifier, required with <paramref name="ScriptText"/>.</param>
/// <param name="Prompt">Provider-specific direction for the performance.</param>
/// <param name="AspectRatio">Requested aspect ratio, for example <c>16:9</c>.</param>
/// <param name="Resolution">Provider-defined resolution name.</param>
/// <param name="Fit">Provider-defined framing mode.</param>
/// <param name="Background">Provider-defined background setting.</param>
/// <param name="DurationSeconds">Requested duration, when the provider accepts one.</param>
/// <param name="AvatarId">Provider-scoped identifier of a stored avatar.</param>
/// <param name="Engine">Provider-defined engine or model name.</param>
/// <param name="Expressiveness">Provider-defined expressiveness setting.</param>
/// <param name="GenerateCaptions">Asks for a subtitle file next to the video.</param>
/// <param name="Video">The source video bytes; needs <paramref name="VideoContentType"/>. Mutually exclusive with image fields.</param>
/// <param name="VideoContentType">The media type of <paramref name="Video"/>.</param>
/// <param name="VideoUri">Alternative to <paramref name="Video"/>: an absolute https URL of the source video.</param>
/// <param name="FramesPerSecond">Optional output frame rate override when the provider accepts one.</param>
public sealed record TalkingAvatarGenerationRequest(
    byte[]? Image = null,
    string? ImageContentType = null,
    string? ImageUri = null,
    byte[]? Audio = null,
    string? AudioContentType = null,
    string? AudioUri = null,
    string? ScriptText = null,
    string? VoiceProfileId = null,
    string? Prompt = null,
    string? AspectRatio = null,
    string? Resolution = null,
    string? Fit = null,
    string? Background = null,
    int? DurationSeconds = null,
    string? AvatarId = null,
    string? Engine = null,
    string? Expressiveness = null,
    bool GenerateCaptions = false,
    byte[]? Video = null,
    string? VideoContentType = null,
    string? VideoUri = null,
    int? FramesPerSecond = null);

/// <summary>A generated talking-avatar video with its optional thumbnail and subtitle files.</summary>
public sealed record GeneratedTalkingAvatar(
    byte[] Content,
    string ContentType,
    int DurationSeconds,
    string? ProviderRequestId = null,
    string? SourceUri = null,
    byte[]? Thumbnail = null,
    string? ThumbnailContentType = null,
    byte[]? Subtitle = null,
    string? SubtitleContentType = null,
    GenerationUsage? Usage = null)
{
    /// <summary>
    /// True when <see cref="DurationSeconds"/> is a requested or default value and not a length the provider reported or
    /// that was read from the file, so the cost of the video is an estimate.
    /// </summary>
    public bool DurationIsEstimated { get; init; }
}

/// <summary>The outcome of one talking-avatar generation.</summary>
public sealed record TalkingAvatarGenerationResult(
    GeneratedTalkingAvatar Video,
    string ProviderName,
    string? ModelId = null);

/// <summary>
/// Plain, dependency-free validation of a <see cref="TalkingAvatarGenerationRequest"/>: exactly one visual source
/// (image or video bytes with its content type, or its absolute <c>https</c> URI), exactly one speech source (<c>Audio</c> with
/// <c>AudioContentType</c>, or <c>AudioUri</c>, or <c>ScriptText</c> with <c>VoiceProfileId</c>), and absolute
/// https URIs.
/// </summary>
public static class TalkingAvatarGenerationRequestValidator
{
    /// <summary>Returns a message describing the first problem, or null when the request is valid.</summary>
    public static string? Validate(TalkingAvatarGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var hasImageBytes = request.Image is { Length: > 0 };
        var hasImageUri = !string.IsNullOrWhiteSpace(request.ImageUri);
        var hasVideoBytes = request.Video is { Length: > 0 };
        var hasVideoUri = !string.IsNullOrWhiteSpace(request.VideoUri);
        var visualSources = (hasImageBytes ? 1 : 0) + (hasImageUri ? 1 : 0) + (hasVideoBytes ? 1 : 0) + (hasVideoUri ? 1 : 0);
        if (visualSources == 0)
        {
            return "A visual source is required: image or video bytes, or an image or video URI.";
        }

        if (visualSources > 1)
        {
            return "Provide exactly one visual source: image bytes, image URI, video bytes, or video URI.";
        }

        if (hasImageBytes && string.IsNullOrWhiteSpace(request.ImageContentType))
        {
            return "Image bytes require an image content type.";
        }

        if (hasImageUri && !IsAbsoluteHttps(request.ImageUri!))
        {
            return "The image URI must be an absolute https URI.";
        }

        if (hasVideoBytes && string.IsNullOrWhiteSpace(request.VideoContentType))
        {
            return "Video bytes require a video content type.";
        }

        if (hasVideoUri && !IsAbsoluteHttps(request.VideoUri!))
        {
            return "The video URI must be an absolute https URI.";
        }

        var hasAudioBytes = request.Audio is { Length: > 0 };
        var hasAudioUri = !string.IsNullOrWhiteSpace(request.AudioUri);
        var hasScript = !string.IsNullOrWhiteSpace(request.ScriptText);
        var speechSources = (hasAudioBytes ? 1 : 0) + (hasAudioUri ? 1 : 0) + (hasScript ? 1 : 0);
        if (speechSources == 0)
        {
            return "A speech source is required: audio bytes, an audio URI, or a script with a voice.";
        }

        if (speechSources > 1)
        {
            return "Provide exactly one speech source: audio bytes, an audio URI, or a script.";
        }

        if (hasAudioBytes && string.IsNullOrWhiteSpace(request.AudioContentType))
        {
            return "Audio bytes require an audio content type.";
        }

        if (hasAudioUri && !IsAbsoluteHttps(request.AudioUri!))
        {
            return "The audio URI must be an absolute https URI.";
        }

        if (hasScript && string.IsNullOrWhiteSpace(request.VoiceProfileId))
        {
            return "A script requires a voice profile id.";
        }

        if (request.FramesPerSecond is <= 0)
        {
            return "Frames per second must be positive.";
        }

        return null;
    }

    private static bool IsAbsoluteHttps(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}
