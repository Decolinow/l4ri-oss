using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Providers.Runway.Video;

/// <summary>
/// A Runway call that ran out of time without the caller cancelling it: the deadline of the call
/// (<see cref="Configuration.RunwayOptions.TimeoutSeconds"/>) or the polling budget. The task may still finish on the provider side
/// and is already paid for, so <see cref="Handle"/> names it when it was created; fetch it later with the handle instead of submitting again.
/// </summary>
public sealed class RunwayTimeoutException : TimeoutException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What ran out of time.</param>
    /// <param name="handle">The handle of the task that was already created, or <c>null</c> when the time ran out before the task id was known.</param>
    /// <param name="innerException">The underlying cancellation, if any.</param>
    public RunwayTimeoutException(string message, GenerationJobHandle? handle, Exception? innerException = null)
        : base(message, innerException)
    {
        Handle = handle;
    }

    /// <summary>The handle of the created task, or <c>null</c> when none was created yet (the outcome of the create call is then unknown).</summary>
    public GenerationJobHandle? Handle { get; }
}
