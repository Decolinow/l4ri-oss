using System.Text.RegularExpressions;

namespace Lari.AI.Social.X.Infrastructure;

/// <summary>The stable error codes of the X adapter that are not a bare HTTP status.</summary>
public static class XErrorCodes
{
    /// <summary>The post request did not complete after it was sent, so X may have published it. Not retryable.</summary>
    public const string OutcomeUnknown = "x_outcome_unknown";

    /// <summary>The post id is not numeric, so it is not placed in a request path.</summary>
    public const string InvalidPostId = "invalid_post_id";
}

/// <summary>Strict validation of an X post id (digits) before it is placed in a path.</summary>
internal static partial class XPostId
{
    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);

    [GeneratedRegex(@"^[0-9]{1,32}\z")]
    private static partial Regex Pattern();
}
