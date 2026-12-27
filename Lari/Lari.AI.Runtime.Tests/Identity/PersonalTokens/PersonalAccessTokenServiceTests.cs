using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.PersonalTokens;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.PersonalTokens;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity.PersonalTokens;

/// <summary>Personal access tokens: creation, the one-time value, the stored hash, expiry, revocation, limited permissions and audit.</summary>
public sealed class PersonalAccessTokenServiceTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class Harness
    {
        public FakeClock Clock { get; } = new(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        public InMemoryPersonalAccessTokenStore Store { get; } = new();
        public InMemorySecurityAuditStore Audit { get; } = new();
        public List<string> OwnerPermissions { get; } = [LariPermissions.RunsExecute, LariPermissions.UsageRead, LariPermissions.IntegrationsManage];
        public bool OwnerHasAccess { get; set; } = true;
        public PersonalAccessTokenService Service { get; }

        public Harness(PersonalAccessTokenOptions? options = null)
        {
            var access = new Mock<IEffectiveAccessResolver>();
            access.Setup(a => a.ResolveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string tenant, string user, CancellationToken _) => ValueTask.FromResult<EffectiveAccess?>(
                    OwnerHasAccess
                        ? new EffectiveAccess(user, tenant, "ana@example.test", "Ana", "ana", ["administrator"], [], [LariRoles.Administrator], OwnerPermissions.ToArray())
                        : null));
            Service = new PersonalAccessTokenService(Store, access.Object, Audit, options, Clock);
        }
    }

    [Fact]
    public async Task TheValueIsShownOnceAndOnlyItsHashIsStored()
    {
        var h = new Harness();

        var result = await h.Service.CreateAsync("Tenant-1", "u1", "ci", [LariPermissions.RunsExecute], TimeSpan.FromDays(7), Ct);

        var created = Assert.IsType<PersonalAccessTokenCreated>(result.Created);
        Assert.StartsWith(PersonalAccessTokenService.ValuePrefix, created.Value, StringComparison.Ordinal);
        Assert.Equal(4 + 43, created.Value.Length);
        var stored = Assert.Single(await h.Store.ListAsync("tenant-1", "u1", Ct));
        Assert.Equal(PersonalAccessTokenService.Hash(created.Value), stored.SecretHash);
        Assert.DoesNotContain(created.Value, stored.SecretHash, StringComparison.Ordinal);
        Assert.Equal(created.Value[..8], stored.TokenPrefix);
        Assert.Equal(h.Clock.Now.AddDays(7), stored.ExpiresAt);
        // The listing carries no value: the only copy is in the creation result.
        Assert.DoesNotContain(created.Value, System.Text.Json.JsonSerializer.Serialize(await h.Service.ListAsync("tenant-1", "u1", Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAdministratorMayGiveATokenACatalogueModulePermission_ButNotAnUnknownOrRestrictedOne()
    {
        var access = new Mock<IEffectiveAccessResolver>();
        access.Setup(a => a.ResolveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveAccess("u1", "t", "ana@example.test", "Ana", "ana", ["administrator"], [], [LariRoles.Administrator], []));
        var entry = new PermissionCatalogEntry("acme.read", "acme", "Read", "Read.", PermissionSources.Module, false, []);
        var restricted = entry with { Id = "acme.approve", RestrictedGrant = true };
        var catalog = new Mock<IPermissionCatalog>();
        catalog.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PermissionCatalogSnapshot([new PermissionCatalogArea("acme", "Acme", 0, [entry, restricted])], []));
        var service = new PersonalAccessTokenService(new InMemoryPersonalAccessTokenStore(), access.Object, catalog: catalog.Object);

        var created = await service.CreateAsync("t", "u1", "x", ["acme.read"], null, Ct);
        var unknown = await service.CreateAsync("t", "u1", "x", ["acme.write"], null, Ct);
        var held = await service.CreateAsync("t", "u1", "x", ["acme.approve"], null, Ct);

        Assert.NotNull(created.Created);
        Assert.Null(unknown.Created);
        Assert.Null(held.Created);
        var principal = await service.AuthenticateAsync(created.Created.Value, Ct);
        Assert.Equal(["acme.read"], principal!.Profile.Permissions);
    }

    [Fact]
    public async Task ATokenCannotHaveAPermissionItsOwnerLacks_OrNoPermissionAtAll()
    {
        var h = new Harness();

        var tooMuch = await h.Service.CreateAsync("t", "u1", "x", [LariPermissions.RunsExecute, LariPermissions.BillingManage], null, Ct);
        var none = await h.Service.CreateAsync("t", "u1", "x", [], null, Ct);

        Assert.Null(tooMuch.Created);
        Assert.Contains(LariPermissions.BillingManage, tooMuch.Error, StringComparison.Ordinal);
        Assert.Contains("at least one permission", none.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", 30)]
    [InlineData("   ", 30)]
    [InlineData("ok", 0)]
    [InlineData("ok", 400)]
    public async Task ABadNameOrLifetimeIsRefused(string name, double days)
    {
        var h = new Harness();

        var result = await h.Service.CreateAsync("t", "u1", name, [LariPermissions.RunsExecute], TimeSpan.FromDays(days), Ct);

        Assert.Null(result.Created);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task ATokenAuthenticatesWithOnlyItsPermissions_AndNoRole()
    {
        var h = new Harness();
        var created = (await h.Service.CreateAsync("t", "u1", "ci", [LariPermissions.RunsExecute], null, Ct)).Created!;

        var principal = await h.Service.AuthenticateAsync(created.Value, Ct);

        Assert.NotNull(principal);
        Assert.Equal(created.Token.Id, principal.TokenId);
        Assert.Equal("u1", principal.Profile.UserId);
        Assert.Equal([LariPermissions.RunsExecute], principal.Profile.Permissions);
        Assert.Empty(principal.Profile.Roles);
        Assert.Empty(principal.Profile.ProfileIds);
    }

    [Fact]
    public async Task APermissionTheOwnerLostStopsWorkingAtOnce_AndAnOwnerWithoutAccessAuthenticatesNothing()
    {
        var h = new Harness();
        var created = (await h.Service.CreateAsync("t", "u1", "ci", [LariPermissions.RunsExecute, LariPermissions.UsageRead], null, Ct)).Created!;
        h.OwnerPermissions.Remove(LariPermissions.UsageRead);

        var principal = await h.Service.AuthenticateAsync(created.Value, Ct);

        Assert.Equal([LariPermissions.RunsExecute], principal!.Profile.Permissions);
        h.OwnerHasAccess = false;
        Assert.Null(await h.Service.AuthenticateAsync(created.Value, Ct));
    }

    [Fact]
    public async Task AnExpiredOrRevokedOrUnknownTokenDoesNotAuthenticate()
    {
        var h = new Harness();
        var expiring = (await h.Service.CreateAsync("t", "u1", "short", [LariPermissions.RunsExecute], TimeSpan.FromHours(1), Ct)).Created!;
        var revoked = (await h.Service.CreateAsync("t", "u1", "revoked", [LariPermissions.RunsExecute], null, Ct)).Created!;
        await h.Service.RevokeAsync("t", revoked.Token.Id, "u1", false, Ct);

        h.Clock.Now = h.Clock.Now.AddHours(2);

        Assert.Null(await h.Service.AuthenticateAsync(expiring.Value, Ct));
        Assert.Null(await h.Service.AuthenticateAsync(revoked.Value, Ct));
        Assert.Null(await h.Service.AuthenticateAsync(PersonalAccessTokenService.ValuePrefix + new string('A', 43), Ct));
        Assert.Null(await h.Service.AuthenticateAsync("not-a-token", Ct));
        Assert.Null(await h.Service.AuthenticateAsync(PersonalAccessTokenService.ValuePrefix + new string('A', 500), Ct));
    }

    [Fact]
    public async Task OnlyTheOwnerOrAnAllowedCallerRevokes_AndATokenOfAnotherTenantIsNotFound()
    {
        var h = new Harness();
        var created = (await h.Service.CreateAsync("t", "u1", "ci", [LariPermissions.RunsExecute], null, Ct)).Created!;

        Assert.Equal(PersonalAccessTokenRevokeResult.Forbidden, await h.Service.RevokeAsync("t", created.Token.Id, "u2", false, Ct));
        Assert.Equal(PersonalAccessTokenRevokeResult.NotFound, await h.Service.RevokeAsync("other", created.Token.Id, "u1", true, Ct));
        Assert.Equal(PersonalAccessTokenRevokeResult.Revoked, await h.Service.RevokeAsync("t", created.Token.Id, "admin", true, Ct));
        Assert.Equal(PersonalAccessTokenRevokeResult.NotFound, await h.Service.RevokeAsync("t", created.Token.Id, "admin", true, Ct));
        var stored = await h.Store.GetAsync("t", created.Token.Id, Ct);
        Assert.Equal(("admin", h.Clock.Now), (stored!.RevokedBy, stored.RevokedAt!.Value));
    }

    [Fact]
    public async Task CreationAndRevocationAreAuditedWithoutTheValue()
    {
        var h = new Harness();
        var created = (await h.Service.CreateAsync("t", "u1", "ci", [LariPermissions.RunsExecute], null, Ct)).Created!;
        await h.Service.RevokeAsync("t", created.Token.Id, "u1", false, Ct);

        var entries = await h.Audit.ListAsync("t", null, 10, Ct);

        Assert.Equal(
            [SecurityAuditAction.PersonalTokenCreated, SecurityAuditAction.PersonalTokenRevoked],
            entries.Select(e => e.Action).Order().ToArray());
        Assert.All(entries, e => Assert.DoesNotContain(created.Value, e.Detail, StringComparison.Ordinal));
        Assert.All(entries, e => Assert.Equal(created.Token.Id.ToString(), e.Identifier));
    }

    [Fact]
    public async Task LastUseIsRecordedAtMostOncePerMinute()
    {
        var h = new Harness();
        var created = (await h.Service.CreateAsync("t", "u1", "ci", [LariPermissions.RunsExecute], null, Ct)).Created!;

        await h.Service.AuthenticateAsync(created.Value, Ct);
        var first = (await h.Store.GetAsync("t", created.Token.Id, Ct))!.LastUsedAt;
        h.Clock.Now = h.Clock.Now.AddSeconds(20);
        await h.Service.AuthenticateAsync(created.Value, Ct);
        var second = (await h.Store.GetAsync("t", created.Token.Id, Ct))!.LastUsedAt;
        h.Clock.Now = h.Clock.Now.AddMinutes(2);
        await h.Service.AuthenticateAsync(created.Value, Ct);
        var third = (await h.Store.GetAsync("t", created.Token.Id, Ct))!.LastUsedAt;

        Assert.Equal(first, second);
        Assert.True(third > second);
    }

    [Fact]
    public async Task AUserHoldsAtMostTheConfiguredNumberOfActiveTokens()
    {
        var h = new Harness(new PersonalAccessTokenOptions { MaxActiveTokensPerUser = 2 });
        var first = (await h.Service.CreateAsync("t", "u1", "a", [LariPermissions.RunsExecute], null, Ct)).Created!;
        await h.Service.CreateAsync("t", "u1", "b", [LariPermissions.RunsExecute], null, Ct);

        var third = await h.Service.CreateAsync("t", "u1", "c", [LariPermissions.RunsExecute], null, Ct);
        await h.Service.RevokeAsync("t", first.Token.Id, "u1", false, Ct);
        var afterRevoke = await h.Service.CreateAsync("t", "u1", "c", [LariPermissions.RunsExecute], null, Ct);

        Assert.Null(third.Created);
        Assert.NotNull(afterRevoke.Created);
        Assert.NotNull((await h.Service.CreateAsync("t", "u2", "other user", [LariPermissions.RunsExecute], null, Ct)).Created);
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
