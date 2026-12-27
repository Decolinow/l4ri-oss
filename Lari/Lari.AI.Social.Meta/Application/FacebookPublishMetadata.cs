using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Meta.Application;

/// <summary>
/// The <c>facebook.*</c> entries of a publish, read with the typed reader. Call
/// <see cref="FacebookMetadataValidator"/> first: an invalid value reads as absent here.
/// </summary>
/// <param name="Format">Lower-case <c>text</c>, <c>photo</c>, <c>link</c>, <c>reel</c> or <c>video</c>, or null when the key is absent.</param>
/// <param name="Unpublished">True for <c>facebook.publish_mode=unpublished</c>; the default is to publish.</param>
/// <param name="Link">The link of a link post, or null.</param>
/// <param name="IsAiGenerated">The AI flag, or null when not set.</param>
/// <param name="Title">The Reel or video title, or null.</param>
/// <param name="BrandedSponsorId">The branded content sponsor Page id from <c>facebook.branded_sponsor_id</c>, or null.</param>
/// <param name="ScheduledPublishAt">The native schedule instant (UTC) from <c>facebook.scheduled_publish_at</c>, or null.</param>
public sealed record FacebookPublishMetadata(
    string? Format,
    bool Unpublished,
    string? Link,
    bool? IsAiGenerated,
    string? Title,
    DateTimeOffset? ScheduledPublishAt = null,
    string? BrandedSponsorId = null)
{
    /// <summary>Reads the <c>facebook.*</c> keys.</summary>
    public static FacebookPublishMetadata Read(IReadOnlyDictionary<string, string>? metadata)
    {
        var format = PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.Facebook.Format)?.ToLowerInvariant();
        if (format is not (PlatformMetadataKeys.Facebook.FormatText or PlatformMetadataKeys.Facebook.FormatPhoto
            or PlatformMetadataKeys.Facebook.FormatLink or PlatformMetadataKeys.Facebook.FormatReel
            or PlatformMetadataKeys.Facebook.FormatVideo))
        {
            format = null;
        }

        var mode = PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.Facebook.PublishMode);
        return new FacebookPublishMetadata(
            format,
            string.Equals(mode, PlatformMetadataKeys.Facebook.ModeUnpublished, StringComparison.OrdinalIgnoreCase),
            PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.Facebook.Link),
            PlatformMetadataReader.GetBool(metadata, PlatformMetadataKeys.Facebook.IsAiGenerated),
            PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.Facebook.Title),
            PlatformMetadataReader.GetInstant(metadata, PlatformMetadataKeys.Facebook.ScheduledPublishAt),
            PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.Facebook.BrandedSponsorId));
    }
}
