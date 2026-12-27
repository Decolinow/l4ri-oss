using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Core.Generation.Ports;

/// <summary>
/// Best-effort cancellation of a provider job whose caller gave up waiting. A synchronous generation call that stops because
/// its caller cancelled uses it before it rethrows, so a paid job that nobody will fetch is not left running at the provider.
/// </summary>
public static class GenerationJobCancellation
{
    /// <summary>How long the provider gets to acknowledge the cancel request before the caller is released.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Asks the provider to cancel the job through <paramref name="client"/> when it supports <see cref="ICancelableGenerationClient"/>.
    /// The request has its own short deadline, is not tied to the cancelled caller, and never throws: the cancellation of an
    /// abandoned job is an attempt and the caller is already leaving with the exception that ended its wait.
    /// </summary>
    /// <param name="client">The client that submitted the job.</param>
    /// <param name="handle">The handle of the job, or <c>null</c> when the job was never created.</param>
    /// <param name="timeout">The deadline of the cancel request; <see cref="DefaultTimeout"/> when omitted.</param>
    /// <returns><c>true</c> when the provider accepted the request.</returns>
    public static async Task<bool> TryCancelAsync(object client, GenerationJobHandle? handle, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (handle is null || client is not ICancelableGenerationClient cancelable)
        {
            return false;
        }

        using var deadline = new CancellationTokenSource(timeout ?? DefaultTimeout);
        try
        {
            await cancelable.CancelAsync(handle, deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
