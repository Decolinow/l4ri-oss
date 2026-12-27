using System.Net;
using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Providers.ComfyUi.Exceptions;

/// <summary>What kind of failure ComfyUI (or its proxy) reported; it decides whether a retry can help.</summary>
public enum ComfyUiErrorCategory
{
    /// <summary>The workflow or a value was refused (400, node errors). Permanent.</summary>
    InvalidWorkflow,

    /// <summary>The token is wrong or missing (401, 403). Permanent.</summary>
    Unauthorized,

    /// <summary>The route or file does not exist (404). Permanent.</summary>
    NotFound,

    /// <summary>The queue is at <c>MaxQueueDepth</c>, or no concurrency slot was free in time. Transient.</summary>
    QueueFull,

    /// <summary>Connection refused, a 502, 503 or 504 from the proxy, or a 429. Transient.</summary>
    Unavailable,

    /// <summary>The deadline passed; the job may still be running. Transient, reconcile by prompt id.</summary>
    Timeout,

    /// <summary>The server ran the job and reported an error (for example out of memory). Permanent for this request.</summary>
    ExecutionFailed,

    /// <summary>The job is neither in the queue nor in the history (a server restart or a cleared queue). Permanent for this job.</summary>
    JobLost,

    /// <summary>The output is missing, is not a valid image or exceeds the size cap. Permanent.</summary>
    InvalidOutput,

    /// <summary>The server answered with a redirect, which is never followed. Permanent.</summary>
    RedirectRefused,

    /// <summary>The server could not confirm cleanup of an uploaded reference image. Permanent until fixed.</summary>
    ReferenceCleanupFailed,

    /// <summary>The server ran out of GPU memory while running the job. Transient: a smaller size or a quieter GPU can succeed.</summary>
    OutOfMemory,

    /// <summary>An answer that cannot be classified. Treated as transient but never retried after the job was accepted.</summary>
    Unknown
}

/// <summary>A failed ComfyUI call. The message never contains the token or the prompt.</summary>
public sealed class ComfyUiException : HttpRequestException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message; it must not contain the token or the prompt.</param>
    /// <param name="category">What kind of failure it is; see <see cref="Category"/>.</param>
    /// <param name="statusCode">The HTTP status code of the answer, when there was one.</param>
    /// <param name="isOutcomeUnknown">Whether the job may have been accepted although no answer was received.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    /// <param name="handle">The handle of the job already submitted or attempted, if any.</param>
    public ComfyUiException(
        string message,
        ComfyUiErrorCategory category,
        HttpStatusCode? statusCode = null,
        bool isOutcomeUnknown = false,
        Exception? innerException = null,
        GenerationJobHandle? handle = null)
        : base(message, innerException, statusCode)
    {
        Category = category;
        IsOutcomeUnknown = isOutcomeUnknown;
        Handle = handle;
    }

    /// <summary>What kind of failure it is; decides whether a retry can help (see <see cref="IsTransient"/>).</summary>
    public ComfyUiErrorCategory Category { get; }

    /// <summary>True when trying the same request again later can succeed.</summary>
    public bool IsTransient => Category is ComfyUiErrorCategory.QueueFull or ComfyUiErrorCategory.Unavailable
        or ComfyUiErrorCategory.Timeout or ComfyUiErrorCategory.OutOfMemory or ComfyUiErrorCategory.Unknown;

    /// <summary>
    /// True when the job may have been accepted although no answer was received. Do not submit it again: reconcile
    /// with <see cref="Handle"/> instead.
    /// </summary>
    public bool IsOutcomeUnknown { get; }

    /// <summary>
    /// How many jobs were ahead of this one in the server queue the last time it was looked at (running jobs plus pending jobs
    /// before it); null when the queue was not read or the job was not listed. Set on a deadline failure.
    /// </summary>
    public int? JobsAhead { get; internal set; }

    /// <summary>The handle of a job that was already submitted (or attempted) when the failure happened.</summary>
    public GenerationJobHandle? Handle { get; internal set; }
}
