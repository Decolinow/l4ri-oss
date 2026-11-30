namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// In-process wake-up of the ingestion recovery worker: the management service notifies it after it queued a document in
/// background mode, so the worker starts without waiting for the next poll. Registered as a singleton; it carries no
/// state beyond "a pass was requested", and replicas without the signal simply poll.
/// </summary>
public sealed class RagIngestionSignal : IDisposable
{
    private readonly SemaphoreSlim _requested = new(0, 1);

    /// <summary>Requests a pass; several requests before the worker wakes collapse into one.</summary>
    public void Notify()
    {
        try
        {
            _requested.Release();
        }
        catch (SemaphoreFullException)
        {
            // A pass is already requested.
        }
        catch (ObjectDisposedException)
        {
            // The host is shutting down.
        }
    }

    /// <summary>Waits until a pass is requested or <paramref name="timeout"/> passes; returns true when it was requested.</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => _requested.WaitAsync(timeout, cancellationToken);

    /// <inheritdoc />
    public void Dispose() => _requested.Dispose();
}
