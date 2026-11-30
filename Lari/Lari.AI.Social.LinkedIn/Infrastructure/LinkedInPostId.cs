using System.Text.RegularExpressions;

namespace Lari.AI.Social.LinkedIn.Infrastructure;

/// <summary>The stable error codes of the LinkedIn adapter that are not a bare HTTP status.</summary>
public static class LinkedInErrorCodes
{
    /// <summary>The post request did not complete after it was sent, so LinkedIn may have published it. Not retryable.</summary>
    public const string OutcomeUnknown = "linkedin_outcome_unknown";

    /// <summary>The post id is not a LinkedIn share or UGC post URN, so it is not placed in a request.</summary>
    public const string InvalidPostId = "invalid_post_id";
}

/// <summary>Strict validation of a LinkedIn post URN (<c>urn:li:share:n</c> or <c>urn:li:ugcPost:n</c>) before it is placed in a path.</summary>
internal static partial class LinkedInPostId
{
    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);

    [GeneratedRegex(@"^urn:li:(?:share|ugcPost):[0-9]{1,32}\z")]
    private static partial Regex Pattern();
}
