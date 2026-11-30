using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Identity;

/// <summary>
/// Behavioral contract every <see cref="IAccessProfileStore"/> must satisfy: create and read, a unique name per tenant by the
/// case-insensitive key, the same name in two tenants, tenant isolation of every method, a compare-and-swap replace (one winner among
/// parallel replaces), a replace that collides with another profile's name, delete, count, list order and a Unicode name. Every test uses
/// its own tenant ids, so adapters that share infrastructure stay isolated.
/// </summary>
public abstract class AccessProfileStoreContractTests : IAsyncLifetime
{
    private IAccessProfileStore? _store;

    protected abstract Task<IAccessProfileStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task Create_ThenGetAndList_RoundTripsTheProfile()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var profile = Profile(tenant, "Support lead", "lari.audit.read", "lari.runs.read_all");

        var created = await store.CreateAsync(profile, Ct);

        Assert.Equal(AccessProfileWriteStatus.Created, created.Status);
        Assert.Equal(1, created.Profile!.Version);
        var loaded = await store.GetAsync(tenant, profile.Id, Ct);
        Assert.NotNull(loaded);
        Assert.Equal("Support lead", loaded.Name);
        Assert.Equal(["lari.audit.read", "lari.runs.read_all"], loaded.Permissions);
        Assert.Equal(tenant, loaded.TenantId);
        Assert.Equal(1, loaded.Version);
        Assert.False(loaded.BuiltIn);
        Assert.Equal("user-1", loaded.CreatedBy);
        Assert.Single(await store.ListAsync(tenant, Ct));
    }

    [Fact]
    public async Task Get_OfAnUnknownId_ReturnsNull()
    {
        var store = RequireStore();

        Assert.Null(await store.GetAsync(NewTenant(), AccessProfileRules.NewCustomId(), Ct));
    }

    [Fact]
    public async Task Create_WithTheSameNameInAnotherCaseOrALookalike_IsRefused()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        await store.CreateAsync(Profile(tenant, "Support lead"), Ct);

        var sameCase = await store.CreateAsync(Profile(tenant, "SUPPORT LEAD"), Ct);
        // A Cyrillic "a" (U+0430) in place of the Latin "a".
        var lookalike = await store.CreateAsync(Profile(tenant, "Support leаd"), Ct);

        Assert.Equal(AccessProfileWriteStatus.NameTaken, sameCase.Status);
        Assert.Equal(AccessProfileWriteStatus.NameTaken, lookalike.Status);
        Assert.Equal(1, await store.CountAsync(tenant, Ct));
    }

    [Fact]
    public async Task Create_WithADuplicateId_IsRefused()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var first = Profile(tenant, "First");
        await store.CreateAsync(first, Ct);

        var duplicate = await store.CreateAsync(first with { Name = "Second", NameKey = AccessProfileRules.NameKey("Second") }, Ct);

        Assert.Equal(AccessProfileWriteStatus.IdTaken, duplicate.Status);
    }

    [Fact]
    public async Task TheSameNameInTwoTenants_IsAllowed_AndTenantsAreIsolated()
    {
        var store = RequireStore();
        var tenantA = NewTenant();
        var tenantB = NewTenant();
        var inA = Profile(tenantA, "Support lead", "lari.audit.read");
        var inB = Profile(tenantB, "Support lead", "lari.secrets.manage");

        Assert.Equal(AccessProfileWriteStatus.Created, (await store.CreateAsync(inA, Ct)).Status);
        Assert.Equal(AccessProfileWriteStatus.Created, (await store.CreateAsync(inB, Ct)).Status);

        Assert.Null(await store.GetAsync(tenantB, inA.Id, Ct));
        Assert.Null(await store.GetAsync(tenantA, inB.Id, Ct));
        Assert.Equal(["lari.audit.read"], (await store.ListAsync(tenantA, Ct)).Single().Permissions);
        Assert.Equal(1, await store.CountAsync(tenantA, Ct));
        Assert.Equal(AccessProfileWriteStatus.NotFound, (await store.ReplaceAsync(inA with { TenantId = tenantB }, 1, Ct)).Status);
        Assert.False(await store.DeleteAsync(tenantB, inA.Id, Ct));
        Assert.NotNull(await store.GetAsync(tenantA, inA.Id, Ct));
    }

    [Fact]
    public async Task Replace_WithTheRightVersion_IncrementsTheVersionAndKeepsTheCreator()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var profile = Profile(tenant, "Support lead", "lari.audit.read");
        await store.CreateAsync(profile, Ct);

        var replaced = await store.ReplaceAsync(
            profile with { Name = "Support leads", Permissions = ["lari.audit.read", "lari.usage.read"], UpdatedBy = "user-2", CreatedBy = "ignored" },
            1,
            Ct);

        Assert.Equal(AccessProfileWriteStatus.Replaced, replaced.Status);
        Assert.Equal(2, replaced.Profile!.Version);
        var loaded = await store.GetAsync(tenant, profile.Id, Ct);
        Assert.Equal(2, loaded!.Version);
        Assert.Equal("Support leads", loaded.Name);
        Assert.Equal(["lari.audit.read", "lari.usage.read"], loaded.Permissions);
        Assert.Equal("user-1", loaded.CreatedBy);
        Assert.Equal("user-2", loaded.UpdatedBy);
    }

    [Fact]
    public async Task Replace_WithAStaleVersion_ReturnsTheCurrentProfileAndChangesNothing()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var profile = Profile(tenant, "Support lead", "lari.audit.read");
        await store.CreateAsync(profile, Ct);
        await store.ReplaceAsync(profile with { Permissions = ["lari.usage.read"] }, 1, Ct);

        var stale = await store.ReplaceAsync(profile with { Permissions = ["lari.secrets.manage"] }, 1, Ct);

        Assert.Equal(AccessProfileWriteStatus.VersionConflict, stale.Status);
        Assert.Equal(2, stale.Profile!.Version);
        Assert.Equal(["lari.usage.read"], stale.Profile.Permissions);
        Assert.Equal(["lari.usage.read"], (await store.GetAsync(tenant, profile.Id, Ct))!.Permissions);
    }

    [Fact]
    public async Task Replace_OfAnUnknownProfile_ReturnsNotFound()
    {
        var store = RequireStore();

        var result = await store.ReplaceAsync(Profile(NewTenant(), "Ghost"), 1, Ct);

        Assert.Equal(AccessProfileWriteStatus.NotFound, result.Status);
    }

    [Fact]
    public async Task Replace_ThatCollidesWithAnotherProfilesName_ReturnsNameTaken()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var first = Profile(tenant, "First");
        var second = Profile(tenant, "Second");
        await store.CreateAsync(first, Ct);
        await store.CreateAsync(second, Ct);

        var collision = await store.ReplaceAsync(second with { Name = "first" }, 1, Ct);
        var keepOwnNameInAnotherCase = await store.ReplaceAsync(second with { Name = "SECOND" }, 1, Ct);

        Assert.Equal(AccessProfileWriteStatus.NameTaken, collision.Status);
        Assert.Equal(AccessProfileWriteStatus.Replaced, keepOwnNameInAnotherCase.Status);
        Assert.Equal("SECOND", (await store.GetAsync(tenant, second.Id, Ct))!.Name);
    }

    [Fact]
    public async Task ParallelReplacesWithTheSameVersion_HaveExactlyOneWinner()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var profile = Profile(tenant, "Contended", "lari.audit.read");
        await store.CreateAsync(profile, Ct);

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(index => Task.Run(async () =>
            (await store.ReplaceAsync(profile with { Description = $"writer {index}" }, 1, Ct)).Status, Ct)));

        Assert.Equal(1, results.Count(status => status == AccessProfileWriteStatus.Replaced));
        Assert.Equal(15, results.Count(status => status == AccessProfileWriteStatus.VersionConflict));
        Assert.Equal(2, (await store.GetAsync(tenant, profile.Id, Ct))!.Version);
    }

    [Fact]
    public async Task ParallelCreatesWithTheSameName_HaveExactlyOneWinner()
    {
        var store = RequireStore();
        var tenant = NewTenant();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            (await store.CreateAsync(Profile(tenant, "Same name"), Ct)).Status, Ct)));

        Assert.Equal(1, results.Count(status => status == AccessProfileWriteStatus.Created));
        Assert.Equal(7, results.Count(status => status == AccessProfileWriteStatus.NameTaken));
        Assert.Equal(1, await store.CountAsync(tenant, Ct));
    }

    [Fact]
    public async Task Delete_RemovesTheProfile_AndFreesTheName()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var profile = Profile(tenant, "Temporary");
        await store.CreateAsync(profile, Ct);

        Assert.True(await store.DeleteAsync(tenant, profile.Id, Ct));
        Assert.False(await store.DeleteAsync(tenant, profile.Id, Ct));

        Assert.Null(await store.GetAsync(tenant, profile.Id, Ct));
        Assert.Equal(0, await store.CountAsync(tenant, Ct));
        Assert.Equal(AccessProfileWriteStatus.Created, (await store.CreateAsync(Profile(tenant, "Temporary"), Ct)).Status);
    }

    [Fact]
    public async Task List_IsOrderedByName_AndCountMatches()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        foreach (var name in new[] { "Charlie", "alpha", "Bravo" })
        {
            await store.CreateAsync(Profile(tenant, name), Ct);
        }

        var listed = await store.ListAsync(tenant, Ct);

        Assert.Equal(["alpha", "Bravo", "Charlie"], listed.Select(profile => profile.Name));
        Assert.Equal(3, await store.CountAsync(tenant, Ct));
        Assert.Empty(await store.ListAsync(NewTenant(), Ct));
    }

    [Fact]
    public async Task ATenantCanHoldTheHundredProfileLimit()
    {
        var store = RequireStore();
        var tenant = NewTenant();

        for (var index = 0; index < AccessProfileLimits.MaxProfilesPerTenant; index++)
        {
            Assert.Equal(AccessProfileWriteStatus.Created, (await store.CreateAsync(Profile(tenant, $"Profile {index:D3}"), Ct)).Status);
        }

        Assert.Equal(AccessProfileLimits.MaxProfilesPerTenant, await store.CountAsync(tenant, Ct));
        Assert.Equal(AccessProfileLimits.MaxProfilesPerTenant, (await store.ListAsync(tenant, Ct)).Count);
    }

    [Fact]
    public async Task AUnicodeNameAndDescription_RoundTrip()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var profile = Profile(tenant, "Suporte à produção 日本語") with { Description = "Linha um\nLinha dois — ç" };

        await store.CreateAsync(profile, Ct);
        var loaded = await store.GetAsync(tenant, profile.Id, Ct);

        Assert.Equal("Suporte à produção 日本語", loaded!.Name);
        Assert.Equal("Linha um\nLinha dois — ç", loaded.Description);
    }

    [Fact]
    public async Task TenantAndIdAreMatchedWithoutCaseOrSurroundingSpaces()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var profile = Profile(tenant, "Support lead");
        await store.CreateAsync(profile, Ct);

        Assert.NotNull(await store.GetAsync($"  {tenant.ToUpperInvariant()} ", $" {profile.Id.ToUpperInvariant()} ", Ct));
        Assert.Equal(1, await store.CountAsync(tenant.ToUpperInvariant(), Ct));
    }

    [Fact]
    public async Task BlankTenant_IsRefused()
    {
        var store = RequireStore();

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.ListAsync(" ", Ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync("", "apf_x", Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IAccessProfileStore RequireStore()
    {
        Assert.SkipWhen(_store is null, "The backing infrastructure for this access profile store is not available.");
        return _store!;
    }

    private static string NewTenant() => $"acp-{Guid.NewGuid():N}";

    private static AccessProfile Profile(string tenant, string name, params string[] permissions)
        => new(
            AccessProfileRules.NewCustomId(),
            tenant,
            name,
            AccessProfileRules.NameKey(name),
            Description: string.Empty,
            permissions,
            BuiltIn: false,
            Version: 1,
            DateTimeOffset.UtcNow,
            CreatedBy: "user-1",
            DateTimeOffset.UtcNow,
            UpdatedBy: "user-1");
}
