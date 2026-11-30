using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Persistence.MongoDB.Identity;
using Lari.AI.Persistence.PostgreSql.Identity;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Verifies the persistence contract that supports single-tenant and
/// multi-tenant operation against the real MongoDB and PostgreSQL
/// adapters. External services are optional in the local test environment;
/// unavailable services are reported as skipped tests, matching the other
/// integration suites in this project.
/// </summary>
public sealed class TenantPersistenceIntegrationTests
{
    [Fact]
    public async Task Mongo_PersistsTenantCatalogMembershipsAndTenantScopedSessionRevocation()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_tenant_mode"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var tenants = new MongoTenantStore(database);
            var memberships = new MongoTenantMembershipStore(database);
            var sessions = new MongoAuthenticationSessionStore(database);
            var ct = TestContext.Current.CancellationToken;
            if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                    () => tenants.MigrateAsync(ct)) ||
                !await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                    () => memberships.MigrateAsync(ct)) ||
                !await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                    () => sessions.MigrateAsync(ct)))
            {
                Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} became unavailable during migration.");
            }

            var first = NewTenant("first", isFirst: true);
            var second = NewTenant("second");

            await tenants.CreateAsync(first, ct);
            await tenants.CreateAsync(second, ct);
            await AssertCatalogAndMembershipAsync(tenants, memberships, first, second, ct);
            await AssertSessionRevocationAsync(sessions, first.Id, second.Id, ct);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(
                database,
                TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task PostgreSql_PersistsTenantCatalogAndMembershipsWithFirstTenantProtection()
    {
        await using var dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (dataSource is null)
        {
            Assert.Skip($"PostgreSQL at {IntegrationInfrastructure.PostgresEndpointForDiagnostics} is not reachable.");
        }

        var tenants = new PostgresTenantStore(dataSource);
        var memberships = new PostgresTenantMembershipStore(dataSource);
        var ct = TestContext.Current.CancellationToken;
        var existingFirst = (await tenants.ListAsync(includeDeleted: true, ct))
            .FirstOrDefault(tenant => tenant.IsFirst);
        var first = existingFirst ?? NewTenant($"first-{Guid.NewGuid():N}", isFirst: true);
        var createdFirst = existingFirst is null;
        var second = NewTenant($"second-{Guid.NewGuid():N}");
        var userId = $"user-{Guid.NewGuid():N}";

        try
        {
            if (createdFirst)
            {
                await tenants.CreateAsync(first, ct);
            }

            await tenants.CreateAsync(second, ct);
            await AssertCatalogAndMembershipAsync(tenants, memberships, first, second, ct, userId);
        }
        finally
        {
            await using var connection = await dataSource.OpenConnectionAsync(ct);
            await using var membershipTable = new NpgsqlCommand(
                "SELECT to_regclass('lari_tenant_memberships') IS NOT NULL",
                connection);
            if (await membershipTable.ExecuteScalarAsync(ct) is true)
            {
                await using var deleteMemberships = new NpgsqlCommand(
                    "DELETE FROM lari_tenant_memberships WHERE user_id = $1 OR tenant_id IN ($2, $3);",
                    connection);
                deleteMemberships.Parameters.AddWithValue(userId);
                deleteMemberships.Parameters.AddWithValue(first.Id);
                deleteMemberships.Parameters.AddWithValue(second.Id);
                await deleteMemberships.ExecuteNonQueryAsync(ct);
            }

            await using var tenantTable = new NpgsqlCommand(
                "SELECT to_regclass('lari_tenants') IS NOT NULL",
                connection);
            if (await tenantTable.ExecuteScalarAsync(ct) is true)
            {
                await using var deleteTenants = new NpgsqlCommand(
                    "DELETE FROM lari_tenants WHERE tenant_id IN ($1, $2);",
                    connection);
                deleteTenants.Parameters.AddWithValue(first.Id);
                deleteTenants.Parameters.AddWithValue(second.Id);
                await deleteTenants.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private static async Task AssertCatalogAndMembershipAsync(
        Lari.AI.Core.Identity.Ports.ITenantStore tenants,
        Lari.AI.Core.Identity.Ports.ITenantMembershipStore memberships,
        Tenant first,
        Tenant second,
        CancellationToken cancellationToken,
        string? userId = null)
    {
        userId ??= $"user-{Guid.NewGuid():N}";

        var resolved = await tenants.GetAsync($"  {first.Id.ToUpperInvariant()}  ", cancellationToken);
        Assert.Equal(first.Id, resolved?.Id);

        var activeTenants = await tenants.ListAsync(cancellationToken: cancellationToken);
        Assert.Contains(activeTenants, tenant => tenant.Id == first.Id);
        Assert.Contains(activeTenants, tenant => tenant.Id == second.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => tenants.SoftDeleteAsync(first.Id, cancellationToken).AsTask());
        // Suspending (or any status other than Active) is refused for the first tenant as well; the stored status is untouched.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => tenants.UpdateAsync(first with { Status = TenantStatus.Suspended }, cancellationToken).AsTask());
        Assert.Equal(TenantStatus.Active, (await tenants.GetAsync(first.Id, cancellationToken))!.Status);
        Assert.True(await tenants.SoftDeleteAsync(second.Id, cancellationToken));
        Assert.DoesNotContain(
            await tenants.ListAsync(cancellationToken: cancellationToken),
            tenant => tenant.Id == second.Id);
        Assert.Contains(
            await tenants.ListAsync(includeDeleted: true, cancellationToken),
            tenant => tenant.Id == second.Id && tenant.Status == TenantStatus.Deleted);

        var membership = await memberships.UpsertAsync(
            new TenantMembership(
                $"  {userId.ToUpperInvariant()}  ",
                $"  {first.Id.ToUpperInvariant()}  ",
                ["Administrator", " administrator "],
                ["lari.tenants.manage", " lari.tenants.manage "],
                true,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow),
            cancellationToken);
        Assert.Equal(userId, membership.UserId);
        Assert.Equal(first.Id, membership.TenantId);
        Assert.Single(membership.Roles);
        Assert.Single(membership.Permissions);

        // Member counts (userCount of the tenant catalog): grouped and per tenant, active members only by default.
        var otherUserId = $"other-{Guid.NewGuid():N}";
        await memberships.UpsertAsync(
            new TenantMembership(otherUserId, first.Id, [], [], false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
            cancellationToken);
        Assert.Equal(1, await memberships.CountByTenantAsync($"  {first.Id.ToUpperInvariant()}  ", cancellationToken: cancellationToken));
        Assert.Equal(2, await memberships.CountByTenantAsync(first.Id, includeInactive: true, cancellationToken));
        Assert.Equal(0, await memberships.CountByTenantAsync(second.Id, cancellationToken: cancellationToken));
        var grouped = await memberships.CountByTenantsAsync([first.Id, second.Id], cancellationToken: cancellationToken);
        Assert.Equal(1, grouped[first.Id]);
        Assert.Equal(0, grouped[second.Id]);
        Assert.Equal(2, (await memberships.CountByTenantsAsync([first.Id], includeInactive: true, cancellationToken))[first.Id]);
        Assert.True(await memberships.DeleteAsync(otherUserId, first.Id, cancellationToken));

        var inactive = await memberships.UpsertAsync(
            membership with { IsActive = false, UpdatedAt = DateTimeOffset.UtcNow },
            cancellationToken);
        Assert.False(inactive.IsActive);
        Assert.Equal(0, await memberships.CountByTenantAsync(first.Id, cancellationToken: cancellationToken));
        Assert.Equal(1, await memberships.CountByTenantAsync(first.Id, includeInactive: true, cancellationToken));
        Assert.Empty(await memberships.ListByUserAsync(userId, cancellationToken: cancellationToken));
        Assert.Single(await memberships.ListByUserAsync(userId, includeInactive: true, cancellationToken));
        Assert.True(await memberships.DeleteAsync(userId, first.Id, cancellationToken));
        Assert.Null(await memberships.GetAsync(userId, first.Id, cancellationToken));
    }

    private static async Task AssertSessionRevocationAsync(
        Lari.AI.Core.Identity.Ports.IAuthenticationSessionStore sessions,
        string revokedTenantId,
        string retainedTenantId,
        CancellationToken cancellationToken)
    {
        var userId = $"session-user-{Guid.NewGuid():N}";
        var revoked = NewSession($"revoked-{Guid.NewGuid():N}", userId, revokedTenantId);
        var retained = NewSession($"retained-{Guid.NewGuid():N}", userId, retainedTenantId);
        await sessions.SetAsync(revoked, cancellationToken);
        await sessions.SetAsync(retained, cancellationToken);

        await sessions.RevokeForUserTenantAsync(userId, revokedTenantId, cancellationToken);

        Assert.Null(await sessions.GetAsync(revoked.TokenHash, cancellationToken));
        Assert.NotNull(await sessions.GetAsync(retained.TokenHash, cancellationToken));
        await sessions.RevokeAsync(retained.TokenHash, cancellationToken);
    }

    private static Tenant NewTenant(string id, bool isFirst = false)
    {
        var now = DateTimeOffset.UtcNow;
        return new Tenant(id, $"Tenant {id}", TenantStatus.Active, isFirst, now, now);
    }

    private static AuthenticationSession NewSession(string tokenHash, string userId, string tenantId)
        => new(tokenHash, userId, tenantId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(10));
}
