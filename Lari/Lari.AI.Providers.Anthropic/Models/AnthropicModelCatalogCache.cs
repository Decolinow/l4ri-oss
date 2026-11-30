using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Providers.Anthropic.Models;

/// <summary>One model of the catalog with its capabilities.</summary>
public sealed record AnthropicCatalogModel(LariModelInfo Info, AnthropicModelCapabilities Capabilities);

/// <summary>
/// Per-credential cache of the model list. The key is a SHA-256 of base URL, workspace and API key, so the
/// API key itself is never stored. A failed refresh keeps the stale entry for up to one more TTL and is
/// remembered for one minute so a broken key is not retried on every page open.
/// </summary>
public sealed class AnthropicModelCatalogCache(TimeProvider? timeProvider = null)
{
    /// <summary>How long a failed refresh is remembered: one minute.</summary>
    public static readonly TimeSpan FailureMemory = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Failure> _failures = new(StringComparer.Ordinal);

    /// <summary>Cache key for a credential: the hex SHA-256 of base URL, workspace id and API key.</summary>
    /// <param name="baseUrl">API base URL.</param>
    /// <param name="workspaceId">Workspace id, or null.</param>
    /// <param name="apiKey">API key; only its hash is kept.</param>
    /// <returns>The key.</returns>
    public static string KeyFor(string baseUrl, string? workspaceId, string apiKey)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseUrl + "|" + workspaceId + "|" + apiKey)));

    /// <summary>A fresh entry, or a stale one younger than twice the TTL when <paramref name="allowStale"/>.</summary>
    public IReadOnlyList<AnthropicCatalogModel>? TryGet(string key, TimeSpan ttl, bool allowStale = false)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry)) return null;
            var age = _time.GetUtcNow() - entry.At;
            return age <= ttl || (allowStale && age <= ttl + ttl) ? entry.Models : null;
        }
    }

    /// <summary>Any known entry, however old. Used for request shaping, which never triggers a list call.</summary>
    public AnthropicModelCapabilities? TryGetCapabilities(string key, string modelId)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(key, out var entry)
                ? entry.Models.FirstOrDefault(m => m.Info.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase))?.Capabilities
                : null;
        }
    }

    /// <summary>Stores the model list under <paramref name="key"/> with the current time and clears a recorded failure.</summary>
    /// <param name="key">Key from <see cref="KeyFor"/>.</param>
    /// <param name="models">Models to store.</param>
    public void Store(string key, IReadOnlyList<AnthropicCatalogModel> models)
    {
        lock (_gate)
        {
            _entries[key] = new Entry(_time.GetUtcNow(), models);
            _failures.Remove(key);
        }
    }

    /// <summary>Remembers a failed refresh for <see cref="FailureMemory"/>.</summary>
    /// <param name="key">Key from <see cref="KeyFor"/>.</param>
    /// <param name="error">The failure.</param>
    public void RecordFailure(string key, LariException error)
    {
        lock (_gate) _failures[key] = new Failure(_time.GetUtcNow(), error);
    }

    /// <summary>The failure recorded within the last minute, if any.</summary>
    public LariException? RecentFailure(string key)
    {
        lock (_gate)
            return _failures.TryGetValue(key, out var failure) && _time.GetUtcNow() - failure.At < FailureMemory ? failure.Error : null;
    }

    private sealed record Entry(DateTimeOffset At, IReadOnlyList<AnthropicCatalogModel> Models);
    private sealed record Failure(DateTimeOffset At, LariException Error);
}
