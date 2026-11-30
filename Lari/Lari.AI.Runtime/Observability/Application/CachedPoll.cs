namespace Lari.AI.Runtime.Observability.Application;

/// <summary>
/// The last figure of a store read for an observable gauge. A scrape returns the cached figure at once; when it is older than
/// <c>maxAge</c> a single refresh starts in the background, so a slow or failing store never blocks a scrape and the load on the
/// store does not depend on the scrape interval. A failed read keeps the previous figure (the gauge goes stale, it does not
/// lie); until the first read succeeds the gauge reports nothing.
/// </summary>
internal sealed class CachedPoll<T>
{
    private readonly Func<CancellationToken, Task<T>> _read;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _maxAge;
    private readonly object _gate = new();
    private Task? _refresh;
    private T? _value;
    private bool _hasValue;
    private DateTimeOffset _readAt;

    public CachedPoll(Func<CancellationToken, Task<T>> read, TimeProvider clock, TimeSpan maxAge)
    {
        _read = read;
        _clock = clock;
        _maxAge = maxAge;
    }

    /// <summary>The cached figure, or false before the first successful read. Starts a refresh when the figure is stale.</summary>
    public bool TryGet(out T value)
    {
        lock (_gate)
        {
            if (_refresh is null && _clock.GetUtcNow() - _readAt >= _maxAge)
            {
                _refresh = Task.Run(RefreshCoreAsync);
            }

            value = _value!;
            return _hasValue;
        }
    }

    /// <summary>Reads now and waits for the result (tests, and the first read at start).</summary>
    public Task RefreshAsync()
    {
        lock (_gate)
        {
            return _refresh ??= Task.Run(RefreshCoreAsync);
        }
    }

    private async Task RefreshCoreAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var value = await _read(timeout.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _value = value;
                _hasValue = true;
                _readAt = _clock.GetUtcNow();
            }
        }
        catch (Exception)
        {
            // Keep the previous figure; the next scrape after maxAge tries again.
            lock (_gate)
            {
                _readAt = _clock.GetUtcNow();
            }
        }
        finally
        {
            lock (_gate)
            {
                _refresh = null;
            }
        }
    }
}
