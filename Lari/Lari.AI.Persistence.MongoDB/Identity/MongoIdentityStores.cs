using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>
/// MongoDB-backed <see cref="IUserAccessStore"/> over <c>access_profiles</c>: one <see cref="UserAccessAccount"/> document per user, with
/// the profile embedded. Every lookup is scoped by tenant. E-mail and user name are matched exactly (no case folding in the store).
/// </summary>
public sealed class MongoUserAccessStore : IUserAccessStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<UserAccessAccount> _accounts;

    /// <summary>Binds the store to the <c>access_profiles</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoUserAccessStore(IMongoDatabase database)
    {
        _accounts = database.GetCollection<UserAccessAccount>("access_profiles");
    }

    /// <inheritdoc/>
    /// <remarks>Creates three unique compound indexes: (tenant, e-mail), (tenant, user id) and (tenant, user name, sparse).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var emailIndex = Builders<UserAccessAccount>.IndexKeys
            .Ascending(account => account.Profile.TenantId)
            .Ascending(account => account.Profile.Email);
        var userIndex = Builders<UserAccessAccount>.IndexKeys
            .Ascending(account => account.Profile.TenantId)
            .Ascending(account => account.Profile.UserId);
        var userNameIndex = Builders<UserAccessAccount>.IndexKeys
            .Ascending(account => account.Profile.TenantId)
            .Ascending(account => account.Profile.UserName);

        await _accounts.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<UserAccessAccount>(
                    emailIndex,
                    new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<UserAccessAccount>(
                    userIndex,
                    new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<UserAccessAccount>(
                    userNameIndex,
                    new CreateIndexOptions { Unique = true, Sparse = true })
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> AnyAsync(string tenantId, CancellationToken cancellationToken = default)
        => await _accounts.Find(account => account.Profile.TenantId == tenantId)
            .Limit(1)
            .AnyAsync(cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<UserAccessAccount?> GetByIdAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
        => await _accounts.Find(account =>
                account.Profile.TenantId == tenantId
                && account.Profile.UserId == userId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<UserAccessAccount?> GetByEmailAsync(
        string tenantId,
        string email,
        CancellationToken cancellationToken = default)
        => await _accounts.Find(account =>
                account.Profile.TenantId == tenantId
                && account.Profile.Email == email)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<UserAccessAccount?> GetByUserNameAsync(
        string tenantId,
        string userName,
        CancellationToken cancellationToken = default)
        => await _accounts.Find(account =>
                account.Profile.TenantId == tenantId
                && account.Profile.UserName == userName)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Matches an account of the tenant that has an external login with the given provider and subject.</remarks>
    public async ValueTask<UserAccessAccount?> GetByExternalLoginAsync(
        string tenantId,
        string provider,
        string subject,
        CancellationToken cancellationToken = default)
        => await _accounts.Find(account =>
                account.Profile.TenantId == tenantId
                && account.ExternalLogins.Any(login =>
                    login.Provider == provider && login.Subject == subject))
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Projects only the profile (no credentials), sorted by display name.</remarks>
    public async ValueTask<IReadOnlyList<UserAccessProfile>> ListProfilesAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _accounts.Find(account => account.Profile.TenantId == tenantId)
            .SortBy(account => account.Profile.DisplayName)
            .Project(account => account.Profile)
            .ToListAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Replaces the document with the same tenant and user id, inserting it when absent; a clash with the unique e-mail or user name indexes surfaces as a Mongo duplicate-key exception.</remarks>
    public async ValueTask UpsertAsync(
        UserAccessAccount account,
        CancellationToken cancellationToken = default)
    {
        await _accounts.ReplaceOneAsync(
            current =>
                current.Profile.TenantId == account.Profile.TenantId
                && current.Profile.UserId == account.Profile.UserId,
            account,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Updates only <c>IsActive</c> and <c>UpdatedAt</c> of the stored profile; returns whether an account matched.</remarks>
    public async ValueTask<bool> SetActiveAsync(
        string tenantId,
        string userId,
        bool isActive,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        // Only the two fields: the password hash, the MFA material and the external logins of the stored document stay as they are.
        var result = await _accounts.UpdateOneAsync(
            account => account.Profile.TenantId == tenantId && account.Profile.UserId == userId,
            Builders<UserAccessAccount>.Update
                .Set(account => account.Profile.IsActive, isActive)
                .Set(account => account.Profile.UpdatedAt, updatedAt),
            cancellationToken: cancellationToken);
        return result.MatchedCount > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var result = await _accounts.DeleteOneAsync(
            account => account.Profile.TenantId == tenantId && account.Profile.UserId == userId,
            cancellationToken);
        return result.DeletedCount > 0;
    }
}

/// <summary>MongoDB-backed <see cref="ISystemSettingsStore"/> over <c>system_settings</c>: one document per tenant.</summary>
public sealed class MongoSystemSettingsStore : ISystemSettingsStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<LariSystemSettings> _settings;

    /// <summary>Binds the store to the <c>system_settings</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoSystemSettingsStore(IMongoDatabase database)
    {
        _settings = database.GetCollection<LariSystemSettings>("system_settings");
    }

    /// <inheritdoc/>
    /// <remarks>Creates a unique index on the tenant id.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _settings.Indexes.CreateOneAsync(
            new CreateIndexModel<LariSystemSettings>(
                Builders<LariSystemSettings>.IndexKeys.Ascending(value => value.TenantId),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns <c>LariSystemSettings.CreateDefault</c> for the tenant (not persisted) when none is stored.</remarks>
    public async ValueTask<LariSystemSettings> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _settings.Find(value => value.TenantId == tenantId)
            .FirstOrDefaultAsync(cancellationToken)
            ?? LariSystemSettings.CreateDefault(tenantId);

    /// <inheritdoc/>
    /// <remarks>Replaces the tenant's document, inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(
        LariSystemSettings settings,
        CancellationToken cancellationToken = default)
    {
        await _settings.ReplaceOneAsync(
            value => value.TenantId == settings.TenantId,
            settings,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }
}

/// <summary>
/// MongoDB-backed <see cref="IExternalSignInCodeStore"/> over <c>external_sign_in_codes</c>. Documents are keyed by the code hash (unique
/// index) and removed by a TTL index at their expiry; a code is single use because redeeming deletes it.
/// </summary>
public sealed class MongoExternalSignInCodeStore : IExternalSignInCodeStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<MongoExternalSignInCode> _codes;

    /// <summary>Binds the store to the <c>external_sign_in_codes</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoExternalSignInCodeStore(IMongoDatabase database)
    {
        _codes = database.GetCollection<MongoExternalSignInCode>("external_sign_in_codes");
    }

    /// <inheritdoc/>
    /// <remarks>Creates a unique index on <c>CodeHash</c> and a TTL index (expire after zero seconds) on <c>ExpiresAtUtc</c>.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _codes.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<MongoExternalSignInCode>(
                    Builders<MongoExternalSignInCode>.IndexKeys.Ascending(value => value.CodeHash),
                    new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<MongoExternalSignInCode>(
                    Builders<MongoExternalSignInCode>.IndexKeys.Ascending(value => value.ExpiresAtUtc),
                    new CreateIndexOptions { ExpireAfter = TimeSpan.Zero })
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the document with the same code hash, inserting it when absent.</remarks>
    public async ValueTask SetAsync(
        ExternalSignInCode code,
        CancellationToken cancellationToken = default)
    {
        await _codes.ReplaceOneAsync(
            value => value.CodeHash == code.CodeHash,
            MongoExternalSignInCode.FromDomain(code),
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Atomic find-and-delete of an unexpired code; returns <see langword="null"/> when the code is unknown or already expired. Expiry is compared with the server process clock (<see cref="DateTime.UtcNow"/>).</remarks>
    public async ValueTask<ExternalSignInCode?> RedeemAsync(
        string codeHash,
        CancellationToken cancellationToken = default)
    {
        var value = await _codes.FindOneAndDeleteAsync(
            code => code.CodeHash == codeHash && code.ExpiresAtUtc > DateTime.UtcNow,
            cancellationToken: cancellationToken);
        return value?.ToDomain();
    }

    private sealed record MongoExternalSignInCode(
        string CodeHash,
        string TenantId,
        string UserId,
        DateTime ExpiresAtUtc)
    {
        public static MongoExternalSignInCode FromDomain(ExternalSignInCode code)
            => new(code.CodeHash, code.TenantId, code.UserId, code.ExpiresAt.UtcDateTime);

        public ExternalSignInCode ToDomain()
            => new(
                CodeHash,
                TenantId,
                UserId,
                new DateTimeOffset(DateTime.SpecifyKind(ExpiresAtUtc, DateTimeKind.Utc)));
    }
}

/// <summary>
/// MongoDB-backed <see cref="IAuthenticationSessionStore"/> over <c>authentication_sessions</c>. Sessions are keyed by token hash
/// (unique index) and removed by a TTL index at their expiry; reads ignore sessions that expired but were not yet purged.
/// </summary>
public sealed class MongoAuthenticationSessionStore : IAuthenticationSessionStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<MongoAuthenticationSession> _sessions;

    /// <summary>Binds the store to the <c>authentication_sessions</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoAuthenticationSessionStore(IMongoDatabase database)
    {
        _sessions = database.GetCollection<MongoAuthenticationSession>("authentication_sessions");
    }

    /// <inheritdoc/>
    /// <remarks>Creates a unique index on <c>TokenHash</c> and a TTL index (expire after zero seconds) on <c>ExpiresAtUtc</c>.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _sessions.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<MongoAuthenticationSession>(
                    Builders<MongoAuthenticationSession>.IndexKeys.Ascending(session => session.TokenHash),
                    new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<MongoAuthenticationSession>(
                    Builders<MongoAuthenticationSession>.IndexKeys.Ascending(session => session.ExpiresAtUtc),
                    new CreateIndexOptions { ExpireAfter = TimeSpan.Zero })
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the session with the same token hash, inserting it when absent.</remarks>
    public async ValueTask SetAsync(
        AuthenticationSession session,
        CancellationToken cancellationToken = default)
    {
        await _sessions.ReplaceOneAsync(
            current => current.TokenHash == session.TokenHash,
            MongoAuthenticationSession.FromDomain(session),
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Updates the expiry only of a session that is still there and unexpired; never inserts.</remarks>
    public async ValueTask TouchAsync(
        string tokenHash,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        await _sessions.UpdateOneAsync(
            current => current.TokenHash == tokenHash && current.ExpiresAtUtc > DateTime.UtcNow,
            Builders<MongoAuthenticationSession>.Update
                .Set(current => current.ExpiresAtUtc, expiresAt.UtcDateTime),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see langword="null"/> for an unknown or expired session (compared with <see cref="DateTime.UtcNow"/>).</remarks>
    public async ValueTask<AuthenticationSession?> GetAsync(
        string tokenHash,
        CancellationToken cancellationToken = default)
    {
        var session = await _sessions.Find(current =>
                current.TokenHash == tokenHash
                && current.ExpiresAtUtc > DateTime.UtcNow)
            .FirstOrDefaultAsync(cancellationToken);
        return session?.ToDomain();
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<AuthenticationSession>?> ListForUserTenantAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var sessions = await _sessions.Find(current =>
                current.UserId == userId
                && current.TenantId == tenantId
                && current.ExpiresAtUtc > DateTime.UtcNow)
            .ToListAsync(cancellationToken);
        return [.. sessions.Select(session => session.ToDomain())];
    }

    /// <inheritdoc/>
    public async ValueTask DescribeAsync(
        string tokenHash,
        string? userAgent,
        string? network,
        DateTimeOffset seenAt,
        CancellationToken cancellationToken = default)
    {
        await _sessions.UpdateOneAsync(
            current => current.TokenHash == tokenHash,
            Builders<MongoAuthenticationSession>.Update
                .Set(current => current.UserAgent, userAgent)
                .Set(current => current.Network, network)
                .Set(current => current.LastSeenAtUtc, seenAt.UtcDateTime),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask RevokeAsync(
        string tokenHash,
        CancellationToken cancellationToken = default)
    {
        await _sessions.DeleteOneAsync(
            session => session.TokenHash == tokenHash,
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Deletes every session of the user within the tenant.</remarks>
    public async ValueTask RevokeForUserTenantAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        await _sessions.DeleteManyAsync(
            session => session.UserId == userId && session.TenantId == tenantId,
            cancellationToken);
    }

    private sealed record MongoAuthenticationSession(
        string TokenHash,
        string UserId,
        string TenantId,
        DateTime CreatedAtUtc,
        DateTime ExpiresAtUtc)
    {
        // Not constructor parameters, so a session written before they existed still reads.
        public string? UserAgent { get; init; }

        public string? Network { get; init; }

        public DateTime? LastSeenAtUtc { get; init; }

        public static MongoAuthenticationSession FromDomain(AuthenticationSession session)
            => new(
                session.TokenHash,
                session.UserId,
                session.TenantId,
                session.CreatedAt.UtcDateTime,
                session.ExpiresAt.UtcDateTime)
            {
                UserAgent = session.UserAgent,
                Network = session.Network,
                LastSeenAtUtc = session.LastSeenAt?.UtcDateTime
            };

        public AuthenticationSession ToDomain()
            => new(
                TokenHash,
                UserId,
                TenantId,
                new DateTimeOffset(DateTime.SpecifyKind(CreatedAtUtc, DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(ExpiresAtUtc, DateTimeKind.Utc)))
            {
                UserAgent = UserAgent,
                Network = Network,
                LastSeenAt = LastSeenAtUtc is { } seen ? new DateTimeOffset(DateTime.SpecifyKind(seen, DateTimeKind.Utc)) : null
            };
    }
}
