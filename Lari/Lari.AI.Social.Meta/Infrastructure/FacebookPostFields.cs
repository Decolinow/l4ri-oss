using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>
/// The single per-format table that maps the branded content sponsor id and the AI label to the Graph field of each
/// format. The field names come from Meta's public Page documentation:
/// <list type="bullet">
/// <item>photo (<c>POST /{page-id}/photos</c>): branded content is <c>sponsor_id</c> ("Facebook Page id that is tagged as
/// sponsor in the photo post"); no AI label field is documented;</item>
/// <item>Reel (<c>finish</c> of <c>POST /{page-id}/video_reels</c>): the AI label is <c>is_ai_generated</c>; no branded
/// content field is documented;</item>
/// <item>text and link (<c>POST /{page-id}/feed</c>): neither field is documented.</item>
/// </list>
/// A value for a format without a documented field fails with a stable code instead of being dropped. Eligibility, the
/// required permission or review, <c>sponsor_relationship</c> and the response for an ineligible Page are to be confirmed
/// in the live run; whether an undocumented field would work on another format is not assumed.
/// </summary>
internal static class FacebookPostFields
{
    public const string PhotoSponsorId = "sponsor_id";

    public const string ReelAiLabel = "is_ai_generated";

    /// <summary>The Graph fields to add to the request of <paramref name="format"/>, or the failure when a value has no field.</summary>
    public static (IReadOnlyList<KeyValuePair<string, object>> Fields, PublishResult? Failure) Resolve(
        string format, FacebookPublishMetadata metadata)
    {
        var fields = new List<KeyValuePair<string, object>>();
        var isReel = format == PlatformMetadataKeys.Facebook.FormatReel;
        var isPhoto = format == PlatformMetadataKeys.Facebook.FormatPhoto;

        if (metadata.BrandedSponsorId is { } sponsor)
        {
            if (!isPhoto)
            {
                return (fields, PublishResult.Failure(
                    FacebookErrorCodes.BrandedContentNotSupported,
                    $"No documented Graph field carries branded content for a Facebook {format} post."));
            }

            fields.Add(new(PhotoSponsorId, sponsor));
        }

        if (metadata.IsAiGenerated is { } isAi)
        {
            if (isReel)
            {
                // A Reel sends the flag whenever it is set (true or false), exactly as before.
                fields.Add(new(ReelAiLabel, isAi));
            }
            else if (isAi)
            {
                return (fields, PublishResult.Failure(
                    FacebookErrorCodes.AiLabelNotSupported,
                    $"No documented Graph field carries the AI label for a Facebook {format} post."));
            }
        }

        return (fields, null);
    }
}
