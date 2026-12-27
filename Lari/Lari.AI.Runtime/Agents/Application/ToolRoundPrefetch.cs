using Lari.AI.Runtime.Tools.Pipeline;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// The calls of one model tool round that start before the loop reaches them: the leading read-only calls of the round are prepared in
/// order and then invoked together, up to <c>MaxParallelToolCalls</c> at a time. The loop still publishes the events, records the
/// checkpoint and builds the tool message call by call in the order the model asked, and takes the prepared call and its running
/// invocation from here when it reaches it. A call still running when the round leaves early is cancelled and awaited when the
/// round ends (taken or not), so no invocation outlives the round.
/// </summary>
internal sealed class ToolRoundPrefetch : IAsyncDisposable
{
    private readonly CancellationTokenSource _cancellation;
    private readonly SemaphoreSlim _slots;
    private readonly Dictionary<string, (PreparedToolCall Prepared, Task<ToolCallResult>? Invocation)> _calls = new(StringComparer.Ordinal);
    private readonly List<Task<ToolCallResult>> _started = [];

    /// <summary>Creates the prefetch; at most <paramref name="parallelism"/> invocations run at once.</summary>
    public ToolRoundPrefetch(int parallelism, CancellationToken cancellationToken)
    {
        _slots = new SemaphoreSlim(Math.Max(1, parallelism));
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    /// <summary>The number of calls held (taken ones are removed).</summary>
    public int Count => _calls.Count;

    /// <summary>
    /// Keeps the prepared call. When <paramref name="invoke"/> is given the call is started now, waiting for a free slot first; a call
    /// that is not ready to run is kept without an invocation so the loop does not prepare it a second time.
    /// </summary>
    public void Add(string callId, PreparedToolCall prepared, Func<CancellationToken, ValueTask<ToolCallResult>>? invoke)
    {
        var invocation = invoke is null ? null : RunAsync(invoke);
        if (invocation is not null)
        {
            _started.Add(invocation);
        }

        _calls[callId] = (prepared, invocation);
    }

    /// <summary>Hands over the prepared call and its running invocation (<see langword="null"/> when none was started).</summary>
    public bool TryTake(string callId, out PreparedToolCall prepared, out Task<ToolCallResult>? invocation)
    {
        if (_calls.Remove(callId, out var entry))
        {
            (prepared, invocation) = entry;
            return true;
        }

        prepared = null!;
        invocation = null;
        return false;
    }

    private async Task<ToolCallResult> RunAsync(Func<CancellationToken, ValueTask<ToolCallResult>> invoke)
    {
        await _slots.WaitAsync(_cancellation.Token).ConfigureAwait(false);
        try
        {
            return await invoke(_cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>Cancels what is still running and waits for it, so nothing runs after the round.</summary>
    public async ValueTask DisposeAsync()
    {
        await _cancellation.CancelAsync().ConfigureAwait(false);
        foreach (var invocation in _started)
        {
            try
            {
                await invocation.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A call nobody took has no one to report to; the loop that left the round already has its own outcome.
            }
        }

        _calls.Clear();
        _started.Clear();
        _cancellation.Dispose();
        _slots.Dispose();
    }
}
