namespace Lari.AI.Core.Conversations.Domain;

/// <summary>The state of a job a host module reports progress for.</summary>
public static class MediaJobStates
{
    /// <summary>The job is running (the default).</summary>
    public const string Running = "running";
    /// <summary>The job finished; the result is published as a message.</summary>
    public const string Succeeded = "succeeded";
    /// <summary>The job failed.</summary>
    public const string Failed = "failed";
    /// <summary>The job was canceled.</summary>
    public const string Canceled = "canceled";

    /// <summary>Whether <paramref name="state"/> is one of the four known states.</summary>
    public static bool IsKnown(string? state)
        => state is Running or Succeeded or Failed or Canceled;

    /// <summary>Whether the job has ended in <paramref name="state"/>.</summary>
    public static bool IsTerminal(string? state)
        => state is Succeeded or Failed or Canceled;
}

/// <summary>
/// A progress report of a long job, as a host module publishes it. It is small by design and never carries bytes. Progress is not stored in the
/// conversation.
/// </summary>
/// <param name="JobId">Identifier of the job; the same value is used as the correlation id of the message that delivers the result.</param>
/// <param name="Stage">The phase the job is in, in the host's words (for example <c>voice</c> or <c>lipsync</c>).</param>
/// <param name="Percent">Progress from 0 to 100 when known.</param>
/// <param name="Message">A short note for the user, at most <see cref="MaxMessageLength"/> characters.</param>
/// <param name="State">One of <see cref="MediaJobStates"/>.</param>
public sealed record MediaJobProgress(
    string JobId,
    string Stage,
    int? Percent = null,
    string? Message = null,
    string State = MediaJobStates.Running)
{
    /// <summary>The longest job id and stage.</summary>
    public const int MaxIdLength = 128;
    /// <summary>The longest progress message.</summary>
    public const int MaxMessageLength = 500;
}

/// <summary>
/// A progress report as the session channel holds and delivers it: the report, the strictly increasing revision of its job, and when it was
/// published. A client keeps the highest revision per job and ignores an older one that arrives late.
/// </summary>
/// <param name="Progress">The report.</param>
/// <param name="Revision">Strictly increasing per (session, job).</param>
/// <param name="At">When the report was published.</param>
public sealed record MediaJobProgressUpdate(MediaJobProgress Progress, long Revision, DateTimeOffset At);
