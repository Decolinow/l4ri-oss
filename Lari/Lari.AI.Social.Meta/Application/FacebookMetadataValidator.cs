using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Meta.Application;

/// <summary>
/// The <c>facebook.*</c> metadata rules. Only the keys of Facebook are examined; every other key is ignored. The class
/// is stateless: use <see cref="Instance"/> directly or register it with
/// <see cref="PlatformMetadataValidatorRegistration.AddPlatformMetadataValidator{TValidator}"/>.
/// </summary>
public sealed class FacebookMetadataValidator : IPlatformMetadataValidator
{
    /// <summary>The shared stateless instance.</summary>
    public static FacebookMetadataValidator Instance { get; } = new();

    /// <inheritdoc />
    public string Network => "facebook";

    /// <summary>Validates the metadata and returns the issues found.</summary>
    public PlatformMetadataValidation Validate(IReadOnlyDictionary<string, string>? metadata)
    {
        var issues = new List<PlatformMetadataIssue>();
        Validate(metadata, issues);
        return new PlatformMetadataValidation(issues);
    }

    /// <inheritdoc />
    public void Validate(IReadOnlyDictionary<string, string>? metadata, ICollection<PlatformMetadataIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);
        ValidateRules(metadata, issues);
    }

    private static void ValidateRules(IReadOnlyDictionary<string, string>? metadata, ICollection<PlatformMetadataIssue> issues)
    {
        var format = PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.Facebook.Format);
        if (IsPresent(metadata, PlatformMetadataKeys.Facebook.Format)
            && (format is null || !IsOneOf(
                format,
                PlatformMetadataKeys.Facebook.FormatText,
                PlatformMetadataKeys.Facebook.FormatPhoto,
                PlatformMetadataKeys.Facebook.FormatLink,
                PlatformMetadataKeys.Facebook.FormatReel,
                PlatformMetadataKeys.Facebook.FormatVideo)))
        {
            issues.Add(new(
                PlatformMetadataKeys.Facebook.Format,
                FacebookMetadataErrorCodes.InvalidFacebookFormat,
                "facebook.format must be one of: text, photo, link, reel, video."));
            format = null;
        }

        var mode = PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.Facebook.PublishMode);
        if (IsPresent(metadata, PlatformMetadataKeys.Facebook.PublishMode)
            && (mode is null || !IsOneOf(
                mode, PlatformMetadataKeys.Facebook.ModePublished, PlatformMetadataKeys.Facebook.ModeUnpublished)))
        {
            issues.Add(new(
                PlatformMetadataKeys.Facebook.PublishMode,
                FacebookMetadataErrorCodes.InvalidFacebookPublishMode,
                "facebook.publish_mode must be one of: published, unpublished."));
        }

        if (IsPresent(metadata, PlatformMetadataKeys.Facebook.IsAiGenerated)
            && PlatformMetadataReader.GetBool(metadata, PlatformMetadataKeys.Facebook.IsAiGenerated) is null)
        {
            issues.Add(new(
                PlatformMetadataKeys.Facebook.IsAiGenerated,
                FacebookMetadataErrorCodes.InvalidFacebookIsAiGenerated,
                "facebook.is_ai_generated must be true or false."));
        }

        if (IsPresent(metadata, PlatformMetadataKeys.Facebook.ScheduledPublishAt)
            && PlatformMetadataReader.GetInstant(metadata, PlatformMetadataKeys.Facebook.ScheduledPublishAt) is null)
        {
            issues.Add(new(
                PlatformMetadataKeys.Facebook.ScheduledPublishAt,
                FacebookMetadataErrorCodes.InvalidFacebookScheduledPublishAt,
                "facebook.scheduled_publish_at must be an ISO 8601 instant."));
        }

        if (IsPresent(metadata, PlatformMetadataKeys.Facebook.BrandedSponsorId)
            && !IsSponsorId(PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.Facebook.BrandedSponsorId)))
        {
            issues.Add(new(
                PlatformMetadataKeys.Facebook.BrandedSponsorId,
                FacebookMetadataErrorCodes.InvalidFacebookBrandedSponsorId,
                "facebook.branded_sponsor_id must be a Page id of 1 to 32 digits."));
        }

        var link = PlatformMetadataReader.GetString(metadata, PlatformMetadataKeys.Facebook.Link);
        var linkPresent = IsPresent(metadata, PlatformMetadataKeys.Facebook.Link);
        if (linkPresent && (link is null || !IsHttpUrl(link)))
        {
            issues.Add(new(
                PlatformMetadataKeys.Facebook.Link,
                FacebookMetadataErrorCodes.InvalidFacebookLink,
                "facebook.link must be an absolute http or https URL."));
        }
        else if (linkPresent && format is not null
            && !string.Equals(format, PlatformMetadataKeys.Facebook.FormatLink, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new(
                PlatformMetadataKeys.Facebook.Link,
                FacebookMetadataErrorCodes.FacebookLinkNotAllowed,
                "facebook.link is only accepted with the link format."));
        }

        if (string.Equals(format, PlatformMetadataKeys.Facebook.FormatLink, StringComparison.OrdinalIgnoreCase) && !linkPresent)
        {
            issues.Add(new(
                PlatformMetadataKeys.Facebook.Link,
                FacebookMetadataErrorCodes.FacebookLinkRequired,
                "The link format requires facebook.link."));
        }
    }

    // The same shape rule as the Page id; to be widened only with live evidence.
    private static bool IsSponsorId(string? value)
        => value is { Length: >= 1 and <= 32 } && value.All(char.IsAsciiDigit);

    private static bool IsPresent(IReadOnlyDictionary<string, string>? metadata, string key)
        => metadata is not null && metadata.ContainsKey(key);

    private static bool IsOneOf(string value, params string[] allowed)
        => allowed.Any(candidate => string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase));

    private static bool IsHttpUrl(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrEmpty(uri.Host);
}
