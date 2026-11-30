using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Identity.Infrastructure.InMemory;

/// <summary>
/// Process-local login attempt counters. Each entry expires once it has been idle for
/// <c>entryLifetime</c> and any lockout has ended, so attempts against many distinct
/// identifiers cannot grow the store without bound.
/// </summary>
public sealed class InMemoryLoginAttemptStore : ILoginAttemptStore
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, Entry> _attempts = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _entryLifetime;
    private long _nextSweepTicks;

    /// <summary>
    /// Creates the store; entries are kept for <paramref name="entryLifetime"/> when given, else a default.
    /// </summary>
    public InMemoryLoginAttemptStore(TimeProvider? timeProvider = null, TimeSpan? entryLifetime = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _entryLifetime = entryLifetime ?? TimeSpan.FromMinutes(15);
    }

    /// <inheritdoc />
    public ValueTask<LoginAttemptState?> GetAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        SweepIfDue(now);

        if (_attempts.TryGetValue(key, out var entry))
        {
            if (entry.ExpiresAt > now)
            {
                return ValueTask.FromResult<LoginAttemptState?>(entry.State);
            }

            _attempts.TryRemove(new KeyValuePair<string, Entry>(key, entry));
        }

        return ValueTask.FromResult<LoginAttemptState?>(null);
    }

    /// <inheritdoc />
    public ValueTask SetAsync(
        string key,
        LoginAttemptState state,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        SweepIfDue(now);

        var expiresAt = now.Add(_entryLifetime);
        if (state.LockedUntil is { } lockedUntil && lockedUntil > expiresAt)
        {
            expiresAt = lockedUntil;
        }

        _attempts[key] = new Entry(state, expiresAt);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ResetAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _attempts.TryRemove(key, out _);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Removes every expired entry, at most once per <see cref="SweepInterval"/>, so a steady
    /// stream of distinct identifiers cannot make each access scan the whole store.
    /// </summary>
    private void SweepIfDue(DateTimeOffset now)
    {
        var due = Interlocked.Read(ref _nextSweepTicks);
        if (now.UtcTicks < due
            || Interlocked.CompareExchange(ref _nextSweepTicks, now.UtcTicks + SweepInterval.Ticks, due) != due)
        {
            return;
        }

        foreach (var pair in _attempts)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _attempts.TryRemove(pair);
            }
        }
    }

    private sealed record Entry(LoginAttemptState State, DateTimeOffset ExpiresAt);
}
