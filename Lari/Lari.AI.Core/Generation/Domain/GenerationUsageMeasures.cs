using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Generation.Domain;

/// <summary>
/// Reads the quantities a price unit bills from a generation result, so a caller passes the result and the
/// <see cref="Lari.AI.Core.Billing.Ports.IGenerationUsageRecorder"/> prices it with the price in force.
/// </summary>
public static class GenerationUsageMeasures
{
    /// <summary>
    /// Images produced = the images of the result. A provider that answers many images in one request repeats that request's usage on
    /// every image, so the images of one provider request id (or of no id) count their usage once, from the first image that carries
    /// it. A provider that makes one request per image reports a distinct request id and its own usage on each image, and those are summed.
    /// Seconds = <see cref="ImageGenerationResult.ComputeDuration"/>, when the provider reports it.
    /// </summary>
    public static MediaUsageMeasure ForImages(ImageGenerationResult result, int inputImages = 0)
    {
        ArgumentNullException.ThrowIfNull(result);
        var perRequest = result.Images
            .GroupBy(image => string.IsNullOrWhiteSpace(image.ProviderRequestId) ? string.Empty : image.ProviderRequestId.Trim(), StringComparer.Ordinal)
            .Select(group => group.Select(image => image.Usage).FirstOrDefault(candidate => candidate is { IsEmpty: false }))
            .Where(usage => usage is not null)
            .Select(usage => usage!)
            .ToList();
        return new MediaUsageMeasure(
            Images: result.Images.Count,
            InputImages: inputImages,
            InputTokens: Sum(perRequest, usage => usage.InputTokens),
            OutputTokens: Sum(perRequest, usage => usage.OutputTokens),
            ThinkingTokens: Sum(perRequest, usage => usage.ThinkingTokens),
            Megapixels: Megapixels(result.Images),
            // The time the hardware worked, so a price per second (a GPU of one's own) can price the call.
            Seconds: result.ComputeDuration is { } ran && ran > TimeSpan.Zero ? (decimal)ran.TotalSeconds : null);
    }

    /// <summary>
    /// The megapixels of input images, read from their headers (width x height / 1,000,000, summed). Null when there is none, or when
    /// the bytes of any of them are absent or not a readable image: never a partial sum.
    /// </summary>
    public static decimal? InputMegapixels(IReadOnlyCollection<byte[]?> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count == 0) return null;
        decimal total = 0m;
        foreach (var image in images)
        {
            if (image is null || ImageDimensions.TryRead(image) is not { } size) return null;
            total += (decimal)size.Width * size.Height / 1_000_000m;
        }

        return total;
    }

    private static long? Sum(List<GenerationUsage> usages, Func<GenerationUsage, long?> pick)
    {
        long? total = null;
        foreach (var usage in usages)
        {
            if (pick(usage) is { } value) total = (total ?? 0) + value;
        }

        return total;
    }

    /// <summary>
    /// The megapixels of the images (width x height / 1,000,000, summed). An image whose size the client did not report is read from
    /// its header; when any image has no readable size the total is unknown (null), never a partial sum.
    /// </summary>
    private static decimal? Megapixels(IReadOnlyList<GeneratedImage> images)
    {
        if (images.Count == 0) return null;
        decimal total = 0m;
        foreach (var image in images)
        {
            var sized = image.WithDimensionsFromContent();
            if (sized.Width is not > 0 || sized.Height is not > 0) return null;
            total += (decimal)sized.Width.Value * sized.Height.Value / 1_000_000m;
        }

        return total;
    }

    /// <summary>
    /// Characters = the provider's billed characters, else the length of the request text; seconds = the provider's
    /// duration, else the result's.
    /// </summary>
    public static MediaUsageMeasure ForSpeech(SpeechSynthesisResult result, SpeechSynthesisRequest? request = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var usage = result.Usage;
        return new MediaUsageMeasure(
            Seconds: PositiveSeconds(usage?.DurationSeconds, result.DurationSeconds),
            Characters: PositiveCharacters(usage?.Characters, request?.Text.Length),
            InputTokens: usage?.InputTokens,
            OutputTokens: usage?.OutputTokens,
            ThinkingTokens: usage?.ThinkingTokens);
    }

    /// <summary>Seconds = the provider's duration, else the clip's.</summary>
    public static MediaUsageMeasure ForVideo(GeneratedVideo video, int inputImages = 0)
    {
        ArgumentNullException.ThrowIfNull(video);
        return new MediaUsageMeasure(
            Seconds: PositiveSeconds(video.Usage?.DurationSeconds, video.DurationSeconds),
            InputImages: inputImages);
    }

    /// <summary>Seconds = the provider's duration, else the clip's.</summary>
    public static MediaUsageMeasure ForAvatar(GeneratedTalkingAvatar avatar)
    {
        ArgumentNullException.ThrowIfNull(avatar);
        return new MediaUsageMeasure(
            Seconds: PositiveSeconds(avatar.Usage?.DurationSeconds, avatar.DurationSeconds));
    }

    /// <summary>
    /// A duration of zero or less means the provider (or the client) did not know it: the clients return 0 when they cannot tell. It is
    /// reported as unknown, so a price per second leaves the call unpriced instead of billing a priced zero. The provider's figure wins when positive.
    /// </summary>
    private static decimal? PositiveSeconds(double? reported, int? clip)
        => reported is > 0 ? (decimal)reported.Value : clip is > 0 ? clip.Value : null;

    private static decimal? PositiveSeconds(double reported, int? clip) => PositiveSeconds((double?)reported, clip);

    private static long? PositiveCharacters(long? reported, int? requested)
        => reported is > 0 ? reported : requested is > 0 ? requested : null;

    /// <summary>Transcription is billed on the audio it processed: its duration, and the tokens a provider reports.</summary>
    public static MediaUsageMeasure ForTranscription(double audioSeconds, GenerationUsage? usage = null)
        => new(
            Seconds: PositiveSeconds(audioSeconds, null),
            InputTokens: usage?.InputTokens,
            OutputTokens: usage?.OutputTokens,
            ThinkingTokens: usage?.ThinkingTokens);
}
