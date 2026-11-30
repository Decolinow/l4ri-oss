using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>
/// Durable login-attempt counters (collection <c>login_attempts</c>), so a lockout survives an API restart and is shared
/// by replicas. An entry expires once it has been idle for <see cref="DefaultEntryLifetime"/> and any lockout has
/// ended; a TTL index removes expired rows and reads ignore a row that is past its expiry but not yet removed.
/// </summary>
public sealed class MongoLoginAttemptStore : ILoginAttemptStore, IMongoCollectionMigration
{
    /// <summary>Idle time after which an entry (without a lockout) is dropped; the in-memory store uses the same value.</summary>
    public static readonly TimeSpan DefaultEntryLifetime = TimeSpan.FromMinutes(15);

    private readonly IMongoCollection<LoginAttemptDocument> _attempts;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _entryLifetime;

    /// <summary>Creates the store with the system clock and <see cref="DefaultEntryLifetime"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoLoginAttemptStore(IMongoDatabase database)
        : this(database, null, null)
    {
    }

    /// <summary>Creates the store over the <c>login_attempts</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    /// <param name="timeProvider">Time source for expiry; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    /// <param name="entryLifetime">Idle time before an entry expires; <see cref="DefaultEntryLifetime"/> when <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> is <see langword="null"/>.</exception>
    public MongoLoginAttemptStore(IMongoDatabase database, TimeProvider? timeProvider, TimeSpan? entryLifetime)
    {
        ArgumentNullException.ThrowIfNull(database);
        _attempts = database.GetCollection<LoginAttemptDocument>("login_attempts");
        _timeProvider = timeProvider ?? TimeProvider.System;
        _entryLifetime = entryLifetime ?? DefaultEntryLifetime;
    }

    /// <inheritdoc/>
    /// <remarks>Creates a TTL index (expire after zero seconds) on <c>ExpiresAtUtc</c>.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _attempts.Indexes.CreateOneAsync(
            new CreateIndexModel<LoginAttemptDocument>(
                Builders<LoginAttemptDocument>.IndexKeys.Ascending(attempt => attempt.ExpiresAtUtc),
                new CreateIndexOptions { ExpireAfter = TimeSpan.Zero }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see langword="null"/> for an unknown key or a row past its expiry that the TTL index has not removed yet. Throws <see cref="ArgumentException"/> when <paramref name="key"/> is null or empty.</remarks>
    public async ValueTask<LoginAttemptState?> GetAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var document = await _attempts
            .Find(attempt => attempt.Key == key && attempt.ExpiresAtUtc > now)
            .FirstOrDefaultAsync(cancellationToken);
        return document is null
            ? null
            : new LoginAttemptState(
                document.FailureCount,
                document.LockedUntilUtc is { } lockedUntil
                    ? new DateTimeOffset(DateTime.SpecifyKind(lockedUntil, DateTimeKind.Utc))
                    : null);
    }

    /// <inheritdoc/>
    /// <remarks>Upserts the row keyed by <paramref name="key"/>; it expires after the entry lifetime, or at the end of the lockout when that is later. Throws <see cref="ArgumentException"/> when <paramref name="key"/> is null or empty.</remarks>
    public async ValueTask SetAsync(
        string key,
        LoginAttemptState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(state);
        var expiresAt = _timeProvider.GetUtcNow().Add(_entryLifetime);
        if (state.LockedUntil is { } lockedUntil && lockedUntil > expiresAt)
        {
            expiresAt = lockedUntil;
        }

        await _attempts.ReplaceOneAsync(
            attempt => attempt.Key == key,
            new LoginAttemptDocument
            {
                Key = key,
                FailureCount = state.FailureCount,
                LockedUntilUtc = state.LockedUntil?.UtcDateTime,
                ExpiresAtUtc = expiresAt.UtcDateTime
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Deletes the row; throws <see cref="ArgumentException"/> when <paramref name="key"/> is null or empty.</remarks>
    public async ValueTask ResetAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        await _attempts.DeleteOneAsync(attempt => attempt.Key == key, cancellationToken);
    }

    private sealed class LoginAttemptDocument
    {
        [BsonId]
        public string Key { get; set; } = string.Empty;

        public int FailureCount { get; set; }

        public DateTime? LockedUntilUtc { get; set; }

        public DateTime ExpiresAtUtc { get; set; }
    }
}
