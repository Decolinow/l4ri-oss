using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Identity.Infrastructure.InMemory;

/// <summary>Process-local <see cref="IUserPreferencesStore"/>.</summary>
public sealed class InMemoryUserPreferencesStore : IUserPreferencesStore
{
    private readonly ConcurrentDictionary<string, UserPreferences> _documents =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<UserPreferences?> GetAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _documents.TryGetValue(Key(tenantId, userId), out var document);
        return ValueTask.FromResult(document);
    }

    /// <inheritdoc />
    public ValueTask<UserPreferences> UpsertAsync(
        UserPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = preferences with
        {
            TenantId = NormalizePart(preferences.TenantId, nameof(preferences.TenantId)),
            UserId = NormalizePart(preferences.UserId, nameof(preferences.UserId)),
            Values = new Dictionary<string, string>(preferences.Values ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        };
        _documents[Key(normalized.TenantId, normalized.UserId)] = normalized;
        return ValueTask.FromResult(normalized);
    }

    private static string NormalizePart(string value, string parameterName)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", parameterName)
            : value.Trim().ToLowerInvariant();

    private static string Key(string tenantId, string userId)
        => $"{NormalizePart(tenantId, nameof(tenantId))}:{NormalizePart(userId, nameof(userId))}";
}
