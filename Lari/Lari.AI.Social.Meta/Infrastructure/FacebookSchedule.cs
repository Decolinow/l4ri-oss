using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>
/// Resolves the native schedule of a Facebook publish. The instant comes from <c>facebook.scheduled_publish_at</c>
/// first and from <see cref="PublishableContent.ScheduledFor"/> second. Only "not in the future" is rejected here: the
/// minimum lead time and the maximum horizon Facebook accepts are to be confirmed in the live run and are not hard-coded.
/// </summary>
internal static class FacebookSchedule
{
    public static (DateTimeOffset? At, PublishResult? Failure) Resolve(
        PublishableContent content, FacebookPublishMetadata metadata, TimeProvider time)
    {
        var at = metadata.ScheduledPublishAt ?? content.ScheduledFor;
        if (at is null)
        {
            return (null, null);
        }

        if (metadata.Unpublished)
        {
            return (null, PublishResult.Failure(
                FacebookErrorCodes.ScheduleConflictsWithUnpublished,
                "A scheduled Facebook post cannot be combined with facebook.publish_mode = unpublished."));
        }

        if (at.Value <= time.GetUtcNow())
        {
            return (null, PublishResult.Failure(
                FacebookErrorCodes.ScheduleInPast, "The Facebook schedule instant must be in the future."));
        }

        return (at, null);
    }

    /// <summary>Unix seconds, the value type assumed for <c>scheduled_publish_time</c> (to be confirmed in the live run).</summary>
    public static long ToUnixSeconds(DateTimeOffset instant) => instant.ToUnixTimeSeconds();
}
