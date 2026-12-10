using System.Text.RegularExpressions;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Wire;

namespace Lari.AI.Providers.GoogleGemini.Media;

/// <summary>
/// The checks that run before any network call. A request the service cannot honour, or that would exceed a host ceiling,
/// is refused here with <see cref="ArgumentException"/>: nothing is sent, nothing is billed and nothing is silently
/// changed (a reference is never dropped, a mask is never ignored, a size is never lowered behind the caller's back).
/// </summary>
internal static partial class GeminiRules
{
    public const int MaxPromptCharacters = 8000;
    public const int MaxImageReferences = 14;
    public const int MaxVideoReferences = 6;
    public const int MinVideoSeconds = 3;

    private static readonly string[] ImageTypes = ["image/png", "image/jpeg", "image/webp"];

    /// <summary>The aspect ratios the image models document. The extreme ratios exist only on some models; the service decides.</summary>
    public static readonly IReadOnlyList<string> ImageAspectRatios =
        ["1:1", "2:3", "3:2", "3:4", "4:3", "4:5", "5:4", "9:16", "16:9", "21:9", "1:4", "4:1", "1:8", "8:1"];

    public static readonly IReadOnlyList<string> VideoAspectRatios = ["9:16", "16:9"];

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex ModelIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,199}$")]
    private static partial Regex InteractionIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,99}$")]
    private static partial Regex VoiceIdPattern();

    /// <summary>A prebuilt voice name (<c>Kore</c>) or a custom voice id (<c>voice_...</c>, <c>voicekey_...</c>).</summary>
    public static bool IsVoiceId(string? value) => value is not null && VoiceIdPattern().IsMatch(value);

    public static bool IsModelId(string? value) => value is not null && ModelIdPattern().IsMatch(value);

    /// <summary>Returns the interaction id of a handle, without the optional <c>interactions/</c> prefix, or null when it is not a plain id.</summary>
    public static string? InteractionId(string? value)
    {
        var id = value?.Trim();
        if (id is not null && id.StartsWith("interactions/", StringComparison.Ordinal))
        {
            id = id["interactions/".Length..];
        }

        return id is not null && InteractionIdPattern().IsMatch(id) ? id : null;
    }

    public static void Prompt(string? prompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (prompt.Length > MaxPromptCharacters)
        {
            throw new ArgumentException($"The prompt has more than {MaxPromptCharacters} characters.", nameof(prompt));
        }
    }

    public static string? AspectRatio(string? value, IReadOnlyList<string> allowed, string kind)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var ratio = value.Trim();
        return allowed.Contains(ratio, StringComparer.Ordinal)
            ? ratio
            : throw new ArgumentException(
                $"The {kind} aspect ratio '{ratio}' is not supported; use one of {string.Join(", ", allowed)}.", nameof(value));
    }

    /// <summary>
    /// Resolves the image size: the module default when <paramref name="quality"/> is empty, an explicit size
    /// (<c>1K</c>, <c>2K</c>, <c>4K</c>) or an alias. A size above the host ceiling or above what the model offers is refused.
    /// </summary>
    public static string ImageSize(GeminiOptions options, string? quality)
    {
        var requested = string.IsNullOrWhiteSpace(quality)
            ? options.ImageSize
            : quality.Trim().ToLowerInvariant() switch
            {
                "low" => "1K",
                "standard" or "auto" or "default" => options.ImageSize,
                "hd" or "high" => "2K",
                var other => GeminiTiers.NormalizeImageSize(other)
                    ?? throw new ArgumentException(
                        $"The image quality '{quality}' is not supported; use 1K, 2K, 4K, low, standard or hd.", nameof(quality))
            };
        if (GeminiTiers.ImageRank(requested) > GeminiTiers.ImageRank(options.MaxImageSize))
        {
            throw new ArgumentException(
                $"The image size {requested} is above the host ceiling {options.MaxImageSize}; only the operator can raise it.", nameof(quality));
        }

        var model = GeminiImageModels.Describe(options.ImageModel);
        if (!model.Sizes.Contains(requested, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                $"The model {options.ImageModel} does not offer the size {requested} (it offers {string.Join(", ", model.Sizes)}).", nameof(quality));
        }

        return requested;
    }

    public static void OutputFormat(string? format)
    {
        if (!string.IsNullOrWhiteSpace(format) && !format.Trim().ToLowerInvariant().EndsWith("png", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The output format '{format}' is not supported; Gemini returns PNG and the module does not convert it.", nameof(format));
        }
    }

    public static void Count(GeminiOptions options, int count)
    {
        if (count < 1 || count > options.MaxImageCount)
        {
            throw new ArgumentException(
                $"Count must be between 1 and {options.MaxImageCount} (each image is one billed call); got {count}.", nameof(count));
        }
    }

    public static List<GeminiInlineImage> ImageReferences(GeminiOptions options, IReadOnlyList<ReferenceAsset>? references)
    {
        var list = new List<GeminiInlineImage>();
        if (references is null || references.Count == 0)
        {
            return list;
        }

        var limit = Math.Min(MaxImageReferences, GeminiImageModels.Describe(options.ImageModel).MaxReferences);
        if (references.Count > limit)
        {
            throw new ArgumentException(
                $"The model {options.ImageModel} takes at most {limit} reference images; got {references.Count}. None is dropped silently.",
                nameof(references));
        }

        // The anchor (identity) reference goes first, the others keep the caller's order.
        foreach (var reference in references.OrderByDescending(IsAnchor))
        {
            list.Add(Inline(reference.IsMaterialized ? reference.Content! : throw NotMaterialized(reference), reference.ContentType));
        }

        return list;
    }

    public static GeminiInlineImage Inline(byte[] content, string? contentType)
    {
        var type = contentType?.Trim().ToLowerInvariant();
        if (content is not { Length: > 0 } || type is null || !ImageTypes.Contains(type))
        {
            throw new ArgumentException("A reference or input image needs content of type image/png, image/jpeg or image/webp.", nameof(content));
        }

        return new GeminiInlineImage(type, content);
    }

    public static List<GeminiVideoImage> VideoReferences(IReadOnlyList<ReferenceAsset>? references)
    {
        var list = new List<GeminiVideoImage>();
        if (references is null || references.Count == 0)
        {
            return list;
        }

        if (references.Count > MaxVideoReferences)
        {
            throw new ArgumentException(
                $"Gemini Omni takes at most {MaxVideoReferences} reference images; got {references.Count}. None is dropped silently.",
                nameof(references));
        }

        foreach (var reference in references.OrderByDescending(IsAnchor))
        {
            var image = Inline(reference.IsMaterialized ? reference.Content! : throw NotMaterialized(reference), reference.ContentType);
            list.Add(new GeminiVideoImage(image.ContentType, image.Content, GeminiVideoImageRole.Reference));
        }

        return list;
    }

    public static string? VideoAspectRatio(string? value) => AspectRatio(value, VideoAspectRatios, "video");

    public static void Duration(GeminiOptions options, int seconds)
    {
        if (seconds < MinVideoSeconds || seconds > GeminiHostPolicy.HardMaxVideoDurationSeconds)
        {
            throw new ArgumentException(
                $"Gemini Omni renders {MinVideoSeconds} to {GeminiHostPolicy.HardMaxVideoDurationSeconds} seconds; got {seconds}.", nameof(seconds));
        }

        if (seconds > options.MaxDurationSeconds)
        {
            throw new ArgumentException(
                $"A video of {seconds} seconds is above the ceiling of {options.MaxDurationSeconds} seconds; only the operator can raise it.", nameof(seconds));
        }
    }

    private static bool IsAnchor(ReferenceAsset reference)
        => string.Equals(reference.Role, "anchor", StringComparison.OrdinalIgnoreCase);

    private static ArgumentException NotMaterialized(ReferenceAsset reference)
        => new(
            $"The reference '{reference.StorageKey}' has no content; materialize it before the call. A reference is never ignored.",
            "references");
}

/// <summary>What the module knows about an image model. An unknown model id gets permissive defaults and the service decides.</summary>
internal sealed record GeminiImageModel(int MaxReferences, IReadOnlyList<string> Sizes);

internal static class GeminiImageModels
{
    private static readonly string[] AllSizes = ["1K", "2K", "4K"];
    private static readonly string[] OneK = ["1K"];

    public static GeminiImageModel Describe(string modelId) => modelId switch
    {
        "gemini-3.1-flash-lite-image" => new(GeminiRules.MaxImageReferences, OneK),
        "gemini-2.5-flash-image" => new(3, OneK),
        _ => new(GeminiRules.MaxImageReferences, AllSizes)
    };
}
