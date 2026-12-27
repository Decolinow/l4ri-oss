namespace Lari.AI.Social.Meta.Application;

/// <summary>The stable error codes of <see cref="FacebookMetadataValidator"/>, used as the <c>ErrorCode</c> of a failed publish.</summary>
public static class FacebookMetadataErrorCodes
{
    /// <summary>Error code: <c>facebook.format</c> is not <c>text</c>, <c>photo</c>, <c>link</c>, <c>reel</c> or <c>video</c>.</summary>
    public const string InvalidFacebookFormat = "invalid_facebook_format";

    /// <summary>Error code: <c>facebook.publish_mode</c> is not <c>published</c> or <c>unpublished</c>.</summary>
    public const string InvalidFacebookPublishMode = "invalid_facebook_publish_mode";

    /// <summary>Error code: <c>facebook.link</c> is not an absolute http or https URL.</summary>
    public const string InvalidFacebookLink = "invalid_facebook_link";

    /// <summary>Error code: the <c>link</c> format has no <c>facebook.link</c>.</summary>
    public const string FacebookLinkRequired = "facebook_link_required";

    /// <summary>Error code: <c>facebook.link</c> is set together with a format that does not carry a link.</summary>
    public const string FacebookLinkNotAllowed = "facebook_link_not_allowed";

    /// <summary>Error code: <c>facebook.is_ai_generated</c> is not <c>true</c> or <c>false</c>.</summary>
    public const string InvalidFacebookIsAiGenerated = "invalid_facebook_is_ai_generated";

    /// <summary>Error code: <c>facebook.scheduled_publish_at</c> is not an ISO 8601 instant.</summary>
    public const string InvalidFacebookScheduledPublishAt = "invalid_facebook_scheduled_publish_at";

    /// <summary>Error code: <c>facebook.branded_sponsor_id</c> is blank or not made of digits only.</summary>
    public const string InvalidFacebookBrandedSponsorId = "invalid_facebook_branded_sponsor_id";
}
