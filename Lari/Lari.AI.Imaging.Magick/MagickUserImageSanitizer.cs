using ImageMagick;
using Lari.AI.Storage.Images;

namespace Lari.AI.Imaging.Magick;

/// <summary>
/// <see cref="IUserImageSanitizer"/> on Magick.NET. The format is the one the inspector found and is passed to the reader
/// explicitly, so ImageMagick never guesses a coder from a name. The size is already bounded by the inspector (4096 px on the longer side, from the headers, before this runs). The
/// process-wide ImageMagick resource limits (memory, disk, time) are lowered, never raised, to values that fit a chat
/// attachment the first time a sanitizer is built, and at most <see cref="MaxConcurrentDecodes"/> images are decoded at once; the others wait. A single frame is required,
/// the orientation tag is applied before it is dropped, and every profile and property is removed before the image is written
/// again. The result is a new file: nothing of the original container (appended bytes, text chunks, EXIF, GPS, XMP) is copied.
/// </summary>
public sealed class MagickUserImageSanitizer : IUserImageSanitizer
{
    private const uint DefaultJpegQuality = 90;
    private const ulong LimitMemoryBytes = 512UL * 1024 * 1024;
    private const ulong LimitDiskBytes = 1024UL * 1024 * 1024;
    private const ulong LimitTimeSeconds = 30;

    /// <summary>How many images are decoded at the same time; further uploads wait for a free slot.</summary>
    public const int MaxConcurrentDecodes = 2;

    private static readonly Lazy<bool> LimitsApplied = new(ApplyResourceLimits);
    private readonly SemaphoreSlim _decodeSlots = new(MaxConcurrentDecodes, MaxConcurrentDecodes);

    /// <summary>Builds the sanitizer and lowers the ImageMagick resource limits once per process.</summary>
    public MagickUserImageSanitizer()
    {
        _ = LimitsApplied.Value;
    }

    /// <inheritdoc />
    public async Task<SanitizedImage> SanitizeAsync(ReadOnlyMemory<byte> source, UserImageFormat format, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _decodeSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Sanitize(source, format), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _decodeSlots.Release();
        }
    }

    private static bool ApplyResourceLimits()
    {
        ResourceLimits.Memory = Math.Min(ResourceLimits.Memory, LimitMemoryBytes);
        ResourceLimits.Disk = Math.Min(ResourceLimits.Disk, LimitDiskBytes);
        ResourceLimits.Time = Math.Min(ResourceLimits.Time, LimitTimeSeconds);
        return true;
    }

    private static SanitizedImage Sanitize(ReadOnlyMemory<byte> source, UserImageFormat format)
    {
        var settings = new MagickReadSettings
        {
            Format = format switch
            {
                UserImageFormat.Png => MagickFormat.Png,
                UserImageFormat.Jpeg => MagickFormat.Jpeg,
                _ => MagickFormat.WebP,
            },
        };

        try
        {
            // The decoder is bounded by what it reports itself, not only by the managed header parse: a file whose headers disagree
            // with its bitstream is refused before any pixel is allocated.
            var pinged = new MagickImageInfo(source.ToArray(), settings);
            if (pinged.Width < UserImageInspector.MinShortSide
                || pinged.Height < UserImageInspector.MinShortSide
                || pinged.Width > UserImageInspector.MaxLongSide
                || pinged.Height > UserImageInspector.MaxLongSide)
            {
                throw new UserImageRejectedException(UserImageRejectedException.Dimensions, "The image dimensions are outside what the decoder accepts.");
            }

            using var frames = new MagickImageCollection(source.Span, settings);
            if (frames.Count != 1)
            {
                throw new UserImageRejectedException(UserImageRejectedException.Animated, "Animated images are not supported. Attach a still image.");
            }

            using var image = frames[0];
            var quality = image.Quality is >= 60 and <= 98 ? image.Quality : DefaultJpegQuality;
            image.AutoOrient();
            image.Strip();
            foreach (var name in image.ProfileNames.ToArray())
            {
                image.RemoveProfile(name);
            }

            foreach (var attribute in image.AttributeNames.ToArray())
            {
                image.RemoveAttribute(attribute);
            }

            image.Format = format switch
            {
                UserImageFormat.Png => MagickFormat.Png,
                UserImageFormat.Jpeg => MagickFormat.Jpeg,
                _ => MagickFormat.WebP,
            };
            if (format == UserImageFormat.Jpeg)
            {
                image.Quality = quality;
            }
            else if (format == UserImageFormat.WebP)
            {
                image.Quality = quality;
            }

            // The output is built from the pixels only: ImageMagick writes no EXIF or text unless a profile or an attribute was set.
            var bytes = image.ToByteArray();
            return new SanitizedImage(bytes, UserImageInfo.ContentTypeOf(format), (int)image.Width, (int)image.Height);
        }
        catch (MagickException)
        {
            throw new UserImageRejectedException(UserImageRejectedException.Malformed, "The image could not be read.");
        }
    }
}
