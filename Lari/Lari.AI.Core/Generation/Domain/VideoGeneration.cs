namespace Lari.AI.Core.Generation.Domain;

/// <summary>
/// A text-to-video or reference-conditioned video-generation request. Video
/// generation is the module's most expensive operation (implementation
/// note: cost-gate every call through <c>GenerationUsageLineItem</c> before
/// invoking a provider) — callers should confirm intent before requesting a
/// long <see cref="DurationSeconds"/>.
/// </summary>
public sealed record VideoGenerationRequest(
    string Prompt,
    IReadOnlyList<ReferenceAsset> References,
    int DurationSeconds,
    string? AspectRatio = null,
    bool GenerateAudio = false,
    string? OutputStorageUri = null);

/// <summary>
/// An image-conditioned video request. <see cref="Image"/> stays required and is the canonical content;
/// <see cref="ImageUri"/> is an alternative transport for providers that accept only a URL: an absolute
/// https, short-lived URL. A provider that needs a URL and gets none fails with a clear message and never
/// builds a data URI on its own.
/// </summary>
public sealed record VideoImageGenerationRequest(
    string Prompt,
    byte[] Image,
    string ContentType,
    int DurationSeconds,
    string? AspectRatio = null,
    string? ImageUri = null);

/// <summary>
/// One generated video before persistence. <c>HasAudioTrack</c> tells whether the file carries an audio track:
/// <c>true</c> or <c>false</c> when the provider (or the file itself) says so, <c>null</c> when it is not known. A caller
/// that must not publish native model audio removes the track downstream when it is <c>true</c> or <c>null</c>.
/// </summary>
public sealed record GeneratedVideo(
    byte[] Content,
    string ContentType,
    int DurationSeconds,
    string? ProviderRequestId = null,
    string? SafetyResult = null,
    string? Watermark = null,
    string? SourceUri = null,
    GenerationUsage? Usage = null,
    bool? HasAudioTrack = null);

/// <summary>
/// The video a provider produced.
/// </summary>
/// <param name="Video">The generated video.</param>
/// <param name="ProviderName">Name of the provider that produced it.</param>
/// <param name="ModelId">Model used; <c>null</c> when the provider does not say.</param>
public sealed record VideoGenerationResult(
    GeneratedVideo Video,
    string ProviderName,
    string? ModelId = null);
