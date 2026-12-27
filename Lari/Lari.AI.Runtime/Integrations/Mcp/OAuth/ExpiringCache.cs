using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>
/// A process-local map whose entries expire and whose size is bounded: when it is full, the expired entries go first and then the
/// entries that expire soonest, so a stream of distinct keys cannot grow it without limit.
/// </summary>
internal sealed class ExpiringCache<TValue>(int maxEntries)
{
    private readonly ConcurrentDictionary<string, (TValue Value, DateTimeOffset Expires)> _entries = new(StringComparer.Ordinal);

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private DateTimeOffset _nextSweep;

    /// <summary>The number of entries held, expired ones included until the next sweep.</summary>
    public int Count => _entries.Count;

    /// <summary>The value for <paramref name="key"/> when it has not expired at <paramref name="now"/>.</summary>
    public bool TryGet(string key, DateTimeOffset now, out TValue value)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.Expires > now)
        {
            value = entry.Value;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>Stores the value until <paramref name="expires"/>, making room first when the cache is full.</summary>
    public void Set(string key, TValue value, DateTimeOffset expires, DateTimeOffset now)
    {
        var full = _entries.Count >= maxEntries && !_entries.ContainsKey(key);
        if (full || now >= _nextSweep)
        {
            _nextSweep = now + SweepInterval;
            RemoveExpired(now);
        }

        if (full)
        {
            Trim();
        }

        _entries[key] = (value, expires);
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        foreach (var pair in _entries)
        {
            if (pair.Value.Expires <= now)
            {
                _entries.TryRemove(pair.Key, out _);
            }
        }
    }

    private void Trim()
    {
        while (_entries.Count >= maxEntries)
        {
            var soonest = _entries.MinBy(pair => pair.Value.Expires);
            if (soonest.Key is null || !_entries.TryRemove(soonest.Key, out _))
            {
                break;
            }
        }
    }
}
