using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;

namespace Lari.Samples.AvatarStudio;

/// <summary>How often and how long to ask a provider about a job.</summary>
/// <param name="InitialDelay">The wait before the second check; it doubles after each check.</param>
/// <param name="MaxDelay">The longest single wait.</param>
/// <param name="MaxAttempts">The number of status checks after which the runner gives up (the job keeps running at the provider).</param>
public sealed record PollPolicy(TimeSpan InitialDelay, TimeSpan MaxDelay, int MaxAttempts)
{
    /// <summary>The wait after check number <paramref name="attempt"/> (1-based): the initial delay, doubled each time, capped.</summary>
    public TimeSpan DelayAfter(int attempt)
    {
        var ticks = InitialDelay.Ticks * Math.Pow(2, Math.Max(0, attempt - 1));
        return TimeSpan.FromTicks((long)Math.Min(ticks, MaxDelay.Ticks));
    }
}

/// <summary>What a polling run ended with.</summary>
/// <param name="Final">The last status the provider reported.</param>
/// <param name="Attempts">How many status checks were made.</param>
/// <param name="Waits">The waits between checks, in order.</param>
public sealed record PollOutcome(GenerationJobStatus Final, int Attempts, IReadOnlyList<TimeSpan> Waits)
{
    /// <summary>True when the provider reported the job completed.</summary>
    public bool Completed => Final.State == GenerationJobState.Completed;

    /// <summary>True when the provider reported the job failed.</summary>
    public bool Failed => Final.State == GenerationJobState.Failed;

    /// <summary>True when the runner gave up while the job was still in progress.</summary>
    public bool CapReached => Final.State == GenerationJobState.InProgress;
}

/// <summary>
/// The poll loop. Core has none (<c>docs/core/generation.md</c>: "Core runs no polling loop: the caller decides when to ask
/// again"), so the example owns one: check, wait with a growing delay, check again, and stop after a cap. The wait is
/// injected so a test runs without sleeping. The runner only reports the final status; fetching the result and saving the
/// handle are the caller's job, which keeps a stopped run restartable.
/// </summary>
public sealed class PollingRunner(Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <summary>Checks the job until it ends or <see cref="PollPolicy.MaxAttempts"/> checks were made.</summary>
    /// <param name="client">The client that owns the job.</param>
    /// <param name="handle">The persisted handle, passed back unchanged.</param>
    /// <param name="policy">How often and how long to ask.</param>
    /// <param name="onCheck">Called after each check with its 1-based number and status.</param>
    /// <param name="cancellationToken">Cancels the loop.</param>
    public async Task<PollOutcome> RunAsync<TRequest, TResult>(
        IAsyncGenerationClient<TRequest, TResult> client,
        GenerationJobHandle handle,
        PollPolicy policy,
        Action<int, GenerationJobStatus>? onCheck = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfLessThan(policy.MaxAttempts, 1);

        var waits = new List<TimeSpan>();
        GenerationJobStatus status = new(GenerationJobState.InProgress);
        for (var attempt = 1; attempt <= policy.MaxAttempts; attempt++)
        {
            status = await client.GetStatusAsync(handle, cancellationToken).ConfigureAwait(false);
            onCheck?.Invoke(attempt, status);
            if (status.State != GenerationJobState.InProgress)
            {
                return new PollOutcome(status, attempt, waits);
            }

            if (attempt < policy.MaxAttempts)
            {
                var wait = policy.DelayAfter(attempt);
                waits.Add(wait);
                await _delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }

        return new PollOutcome(status, policy.MaxAttempts, waits);
    }
}
