using System.Text.RegularExpressions;

namespace Lari.AI.Social.Threads.Infrastructure;

/// <summary>The stable error codes of the Threads adapter that are not a bare HTTP status.</summary>
public static class ThreadsErrorCodes
{
    /// <summary>The publish request did not complete after it was sent, so the post may exist. Not retryable.</summary>
    public const string OutcomeUnknown = "threads_outcome_unknown";

    /// <summary>The post id is not numeric, so it is not placed in a request.</summary>
    public const string InvalidPostId = "invalid_post_id";

    /// <summary>The user id is not numeric.</summary>
    public const string InvalidAccountId = "invalid_account_id";

    /// <summary>An earlier attempt already published the container.</summary>
    public const string ContainerAlreadyPublished = "container_already_published";
}

/// <summary>Threads ids are digits only; anything else is never placed in a path.</summary>
internal static partial class ThreadsId
{
    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);

    [GeneratedRegex(@"^[0-9]{1,32}\z")]
    private static partial Regex Pattern();
}
