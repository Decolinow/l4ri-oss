using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>
/// Limits one tool for one tenant: how many calls may run at once (<see cref="ToolDescriptor.MaxConcurrency"/>) and how many may start in a
/// minute (<see cref="ToolDescriptor.MaxCallsPerMinute"/>). A call that would pass a limit is refused at once; nothing waits. The in-memory
/// implementation counts per process, so with several replicas the effective limit is the configured one times the replicas; a shared
/// implementation (Redis) makes the limit hold across them. A tool without a limit is always granted.
/// </summary>
public interface IToolCallLimiter
{
    /// <summary>
    /// Takes a place for one call. The returned permit says whether the call may run; a granted permit must be disposed when the call
    /// ends, which frees its place in the concurrency count.
    /// </summary>
    /// <param name="tenantId">The tenant the call is made for; the limits are kept per tenant and tool.</param>
    /// <param name="descriptor">The tool and its limits.</param>
    /// <param name="cancellationToken">Cancels the wait for a shared store.</param>
    ValueTask<ToolCallPermit> TryEnterAsync(string tenantId, ToolDescriptor descriptor, CancellationToken cancellationToken = default);
}

/// <summary>The answer of <see cref="IToolCallLimiter"/>: a place for the call, or the reason there is none.</summary>
public sealed class ToolCallPermit : IAsyncDisposable
{
    /// <summary>The reason of a refusal by the per-minute limit.</summary>
    public const string RateReason = "rate";

    /// <summary>The reason of a refusal by the concurrency limit.</summary>
    public const string ConcurrencyReason = "concurrency";

    private readonly Func<ValueTask>? _release;
    private int _released;

    private ToolCallPermit(bool isGranted, string? reason, Func<ValueTask>? release)
    {
        IsGranted = isGranted;
        Reason = reason;
        _release = release;
    }

    /// <summary>A permit for a tool that has no limit: nothing to release.</summary>
    public static ToolCallPermit Unlimited { get; } = new(true, null, null);

    /// <summary>True when the call may run.</summary>
    public bool IsGranted { get; }

    /// <summary>For a refusal, <see cref="RateReason"/> or <see cref="ConcurrencyReason"/>; <see langword="null"/> when granted.</summary>
    public string? Reason { get; }

    /// <summary>A refused call.</summary>
    public static ToolCallPermit Refused(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new ToolCallPermit(false, reason, null);
    }

    /// <summary>A granted call whose place is freed by <paramref name="release"/> when the permit is disposed (once).</summary>
    public static ToolCallPermit Granted(Func<ValueTask> release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return new ToolCallPermit(true, null, release);
    }

    /// <summary>Frees the place of a granted call; further calls do nothing.</summary>
    public ValueTask DisposeAsync()
        => _release is not null && Interlocked.Exchange(ref _released, 1) == 0 ? _release() : ValueTask.CompletedTask;
}
