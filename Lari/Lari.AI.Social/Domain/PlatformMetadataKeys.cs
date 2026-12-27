namespace Lari.AI.Social.Domain;

/// <summary>
/// The names of the <see cref="PublishableContent.PlatformMetadata"/> entries that publishing adapters understand.
/// Values are strings: <c>true</c> / <c>false</c>, invariant integers, comma-separated lists and ISO 8601 instants.
/// An adapter ignores a key it does not know, so a newer caller keeps working against an older adapter.
/// </summary>
public static class PlatformMetadataKeys
{
    /// <summary>Version of the metadata contract.</summary>
    public const string SchemaVersion = "meta.schema";

    /// <summary>Whether the content was generated or materially altered by AI.</summary>
    public const string ContentSynthetic = "content.synthetic";

    /// <summary>Whether the content promotes a product or a paid relationship.</summary>
    public const string ContentCommercial = "content.commercial";

    /// <summary>
    /// The social account the content is published through (<c>socialAccountId</c>). Write and document this name.
    /// Read it through <see cref="Application.PlatformMetadataReader.GetAccountId"/>, which also accepts
    /// <see cref="LegacyAccountId"/>; reading this constant directly would miss entries stored under the old name.
    /// </summary>
    public const string AccountId = "socialAccountId";

    /// <summary>
    /// The deprecated former name of <see cref="AccountId"/> (<c>channelAccountId</c>), still read when
    /// <see cref="AccountId"/> is absent or blank. Deprecated since 0.1.0-beta-01; do not write it in new code.
    /// </summary>
    public const string LegacyAccountId = "channelAccountId";

    /// <summary>The account identifier at the platform.</summary>
    public const string ExternalAccountId = "externalAccountId";

    /// <summary>The disclosure tag shown with a sponsored post.</summary>
    public const string DisclosureTag = "disclosureTag";

    /// <summary>Keys read by the LinkedIn adapter.</summary>
    public static class LinkedIn
    {
        /// <summary>Alternative text of the attached image.</summary>
        public const string AltText = "linkedin.alt_text";
    }

    /// <summary>Keys read by the Threads adapter.</summary>
    public static class Threads
    {
        /// <summary>Alternative text of the attached image.</summary>
        public const string AltText = "threads.alt_text";
    }

    /// <summary>Keys read by the TikTok adapter.</summary>
    public static class TikTok
    {
        /// <summary><c>inbox</c> (default, upload as a draft) or <c>direct</c>. The default is the adapter's <c>DefaultMode</c> option.</summary>
        public const string Mode = "tiktok.mode";

        /// <summary>
        /// Duration of the video in whole seconds, supplied by the caller (the stored object carries no duration).
        /// When present, the publish is checked against the creator's maximum before any upload starts.
        /// </summary>
        public const string VideoDurationSeconds = "tiktok.video_duration_sec";

        /// <summary>Privacy level of the post, for example <c>SELF_ONLY</c>. Required in direct mode.</summary>
        public const string PrivacyLevel = "tiktok.privacy_level";

        /// <summary>Boolean: turn comments off.</summary>
        public const string DisableComment = "tiktok.disable_comment";

        /// <summary>Boolean: turn duets off.</summary>
        public const string DisableDuet = "tiktok.disable_duet";

        /// <summary>Boolean: turn stitches off.</summary>
        public const string DisableStitch = "tiktok.disable_stitch";

        /// <summary>Boolean: the post promotes a third party (branded content).</summary>
        public const string BrandContent = "tiktok.brand_content";

        /// <summary>Boolean: the post promotes the creator's own brand.</summary>
        public const string BrandOrganic = "tiktok.brand_organic";

        /// <summary>Boolean: the video is AI-generated content.</summary>
        public const string IsAigc = "tiktok.is_aigc";

        /// <summary>Integer: cover frame position in milliseconds.</summary>
        public const string CoverMs = "tiktok.cover_ms";
    }

    /// <summary>Keys read by the Instagram adapter.</summary>
    public static class Instagram
    {
        /// <summary>Boolean: the media is AI-generated.</summary>
        public const string IsAiGenerated = "instagram.is_ai_generated";

        /// <summary>Boolean: also show a reel in the feed.</summary>
        public const string ShareToFeed = "instagram.share_to_feed";

        /// <summary>Storage key of the cover image of a reel.</summary>
        public const string CoverAssetKey = "instagram.cover_asset_key";

        /// <summary>Boolean: the post is a paid partnership.</summary>
        public const string PaidPartnership = "instagram.paid_partnership";

        /// <summary>Comma-separated sponsor account ids, at most two.</summary>
        public const string SponsorIds = "instagram.sponsor_ids";
    }

    /// <summary>
    /// Keys read by the Facebook Page adapter (<c>Lari.AI.Social.Meta</c>). Keys of other networks are ignored by it.
    /// </summary>
    public static class Facebook
    {
        /// <summary>
        /// <c>text</c>, <c>photo</c>, <c>link</c>, <c>reel</c> or <c>video</c>. Optional for a post without media (it is then <c>text</c>,
        /// or <c>link</c> when <see cref="Link"/> is set); media is published only when this key names the format.
        /// </summary>
        public const string Format = "facebook.format";

        /// <summary><c>published</c> (default) or <c>unpublished</c> (a post with <c>published=false</c>; a Reel as <c>DRAFT</c>).</summary>
        public const string PublishMode = "facebook.publish_mode";

        /// <summary>Absolute http or https URL of a link post. Required by the <c>link</c> format; not accepted by the others.</summary>
        public const string Link = "facebook.link";

        /// <summary>
        /// Boolean: the post was created or edited by AI. A Reel sends <c>is_ai_generated</c>; <c>true</c> on any other format
        /// fails with <c>facebook_ai_label_not_supported</c> (no documented field), <c>false</c> sends nothing there.
        /// </summary>
        public const string IsAiGenerated = "facebook.is_ai_generated";

        /// <summary>Optional Reel or video title.</summary>
        public const string Title = "facebook.title";

        /// <summary>
        /// ISO 8601 instant for native scheduling of a text, link, photo or Reel post; it wins over
        /// <c>PublishableContent.ScheduledFor</c>. It must be in the future and cannot be combined with
        /// <see cref="PublishMode"/> <c>unpublished</c>. The window Facebook accepts is to be confirmed in the live run.
        /// </summary>
        public const string ScheduledPublishAt = "facebook.scheduled_publish_at";

        /// <summary>
        /// Digits-only sponsor Page id for branded content. A photo sends <c>sponsor_id</c>; the other formats fail with
        /// <c>facebook_branded_content_not_supported</c> (no documented field). Eligibility is to be confirmed in the live run.
        /// </summary>
        public const string BrandedSponsorId = "facebook.branded_sponsor_id";

        /// <summary>Value of <see cref="Format"/>: a text-only post.</summary>
        public const string FormatText = "text";

        /// <summary>Value of <see cref="Format"/>: a photo post from one image.</summary>
        public const string FormatPhoto = "photo";

        /// <summary>Value of <see cref="Format"/>: a link post.</summary>
        public const string FormatLink = "link";

        /// <summary>Value of <see cref="Format"/>: a Page Reel from one video.</summary>
        public const string FormatReel = "reel";

        /// <summary>Value of <see cref="Format"/>: a regular (long, any aspect ratio) Page video from one video, posted to <c>/{page-id}/videos</c>.</summary>
        public const string FormatVideo = "video";

        /// <summary>Value of <see cref="PublishMode"/>: publish now.</summary>
        public const string ModePublished = "published";

        /// <summary>Value of <see cref="PublishMode"/>: create it unpublished (draft).</summary>
        public const string ModeUnpublished = "unpublished";
    }

    /// <summary>Keys read by the YouTube adapter.</summary>
    public static class YouTube
    {
        /// <summary><c>private</c>, <c>unlisted</c> or <c>public</c>; overrides the host default.</summary>
        public const string PrivacyStatus = "youtube.privacy_status";

        /// <summary>Boolean: the video contains realistic synthetic media.</summary>
        public const string ContainsSyntheticMedia = "youtube.contains_synthetic_media";

        /// <summary>Boolean: the video is made for kids. Required.</summary>
        public const string MadeForKids = "youtube.made_for_kids";

        /// <summary>Boolean: the video has a paid product placement.</summary>
        public const string PaidPlacement = "youtube.paid_placement";

        /// <summary>Explicit title; otherwise one is derived from the caption.</summary>
        public const string Title = "youtube.title";

        /// <summary>Video category id.</summary>
        public const string CategoryId = "youtube.category_id";

        /// <summary>Comma-separated tags.</summary>
        public const string Tags = "youtube.tags";

        /// <summary>ISO 8601 instant at which a private video becomes public.</summary>
        public const string PublishAt = "youtube.publish_at";
    }
}
