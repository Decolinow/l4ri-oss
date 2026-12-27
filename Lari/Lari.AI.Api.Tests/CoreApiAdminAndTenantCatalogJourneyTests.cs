using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiAdminAndTenantCatalogJourneyTests
{
    private const string Password = "Valid-password-42!";

    [Fact]
    public async Task EveryAdminControllerRouteRejectsAnonymousAndViewerRequests()
    {
        await using var factory = new CoreApiFactory();
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateUserAsync(
            factory,
            administrator.Client,
            administrator.TenantId,
            "route-viewer",
            [LariRoles.Viewer],
            []);
        var cancellationToken = TestContext.Current.CancellationToken;
        var routes = GetAdminControllerRoutes();

        // A count makes route additions explicit in review; the generated matrix
        // then ensures each published verb/template keeps the same authorization.
        Assert.Equal(46, routes.Length);
        foreach (var (method, path) in routes)
        {
            using var anonymousResponse = await anonymous.SendAsync(
                CreateRequest(method, path), cancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

            using var viewerResponse = await viewer.SendAsync(
                CreateRequest(method, path), cancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, viewerResponse.StatusCode);
        }

        // Read operations reach the action for an administrator. This catches
        // accidental authorization changes separately from the denial matrix.
        foreach (var (method, path) in routes.Where(route => route.Method == "GET"))
        {
            using var response = await administrator.Client.SendAsync(
                CreateRequest(method, path), cancellationToken);
            // The made-up agent and provider of these two routes do not exist; reaching the action answers not found.
            if (path.EndsWith("/versions", StringComparison.Ordinal) || path.EndsWith("/options", StringComparison.Ordinal))
            {
                Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, $"GET {path} returned {response.StatusCode}.");
                continue;
            }

            Assert.True(response.IsSuccessStatusCode, $"GET {path} returned {response.StatusCode}.");
        }

        foreach (var (method, path) in routes.Where(route => route.Method != "GET"))
        {
            using var response = await administrator.Client.SendAsync(
                CreateRequest(method, path), cancellationToken);
            Assert.True(
                (int)response.StatusCode is >= 200 and < 500,
                $"Administrator request {method} {path} unexpectedly returned {response.StatusCode}.");
        }
    }

    [Fact]
    public async Task EveryAdminEndpointInTheOSSHostRejectsAnonymousAndNonPrivilegedUsers()
    {
        await using var factory = new CoreApiFactory();
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateUserAsync(
            factory,
            administrator.Client,
            administrator.TenantId,
            "all-admin-viewer",
            [LariRoles.Viewer],
            []);
        var cancellationToken = TestContext.Current.CancellationToken;
        var routes = GetAllAdminEndpointRoutes(factory);

        Assert.True(routes.Length > 25, "The HTTP matrix must include generic admin controllers beyond AdminController.");
        foreach (var (method, path) in routes)
        {
            using var anonymousResponse = await anonymous.SendAsync(
                CreateRequest(method, path), cancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

            using var viewerResponse = await viewer.SendAsync(
                CreateRequest(method, path), cancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, viewerResponse.StatusCode);
        }
    }

    [Fact]
    public async Task AdminUserDirectoryIsScopedToTheCurrentTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        using var viewerA = await CreateUserAsync(
            factory, tenantA.Client, tenantA.TenantId, "viewer-a", [LariRoles.Viewer], []);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        using var viewerB = await CreateUserAsync(
            factory, tenantB.Client, tenantB.TenantId, "viewer-b", [LariRoles.Viewer], []);
        Assert.NotNull(viewerA.DefaultRequestHeaders.Authorization);
        Assert.NotNull(viewerB.DefaultRequestHeaders.Authorization);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var usersAResponse = await tenantA.Client.GetAsync("/api/admin/users", cancellationToken);
        using var usersBResponse = await tenantB.Client.GetAsync("/api/admin/users", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, usersAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, usersBResponse.StatusCode);
        using var usersA = JsonDocument.Parse(await usersAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var usersB = JsonDocument.Parse(await usersBResponse.Content.ReadAsStringAsync(cancellationToken));
        var namesA = usersA.RootElement.EnumerateArray()
            .Select(user => user.GetProperty("userName").GetString())
            .ToArray();
        var namesB = usersB.RootElement.EnumerateArray()
            .Select(user => user.GetProperty("userName").GetString())
            .ToArray();

        Assert.Contains(namesA, name => name?.StartsWith("viewer-a-", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(namesA, name => name?.StartsWith("viewer-b-", StringComparison.Ordinal) == true);
        Assert.Contains(namesB, name => name?.StartsWith("viewer-b-", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(namesB, name => name?.StartsWith("viewer-a-", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task TenantCatalogRequiresExplicitPermissionAndCompletesLifecycleOverHttp()
    {
        await using var factory = new CoreApiFactory();
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);
        using var anonymous = factory.CreateClient();
        using var roleOnlyAdministrator = await CreateUserAsync(
            factory,
            administrator.Client,
            administrator.TenantId,
            "catalog-role-only",
            [LariRoles.Administrator],
            []);
        using var viewer = await CreateUserAsync(
            factory,
            administrator.Client,
            administrator.TenantId,
            "catalog-viewer",
            [LariRoles.Viewer],
            [LariPermissions.TenantsManage]);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var anonymousList = await anonymous.GetAsync("/api/admin/tenants", cancellationToken);
        using var roleOnlyList = await roleOnlyAdministrator.GetAsync("/api/admin/tenants", cancellationToken);
        using var viewerList = await viewer.GetAsync("/api/admin/tenants", cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, roleOnlyList.StatusCode);
        Assert.Equal(HttpStatusCode.OK, viewerList.StatusCode);

        var tenantId = $"catalog-{Guid.NewGuid():N}";
        using var create = await administrator.Client.PostAsJsonAsync(
            "/api/admin/tenants",
            new { tenantId, displayName = "Catalog journey" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var duplicate = await administrator.Client.PostAsJsonAsync(
            "/api/admin/tenants",
            new { tenantId, displayName = "Duplicate catalog journey" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        using var mode = await administrator.Client.PutAsJsonAsync(
            "/api/admin/tenants/mode",
            new { tenantMode = "MultiTenant" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, mode.StatusCode);

        using var catalogResponse = await administrator.Client.GetAsync("/api/admin/tenants", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, catalogResponse.StatusCode);
        using var catalog = JsonDocument.Parse(await catalogResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("MultiTenant", catalog.RootElement.GetProperty("tenantMode").GetString());
        Assert.Contains(catalog.RootElement.GetProperty("tenants").EnumerateArray(), tenant =>
            tenant.GetProperty("id").GetString() == tenantId
            && tenant.GetProperty("displayName").GetString() == "Catalog journey"
            && tenant.GetProperty("userCount").GetInt32() == 1);

        // The same count on the single-tenant answer; a suspended tenant keeps its member, a deleted one is not found.
        using var oneResponse = await administrator.Client.GetAsync($"/api/admin/tenants/{tenantId}", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, oneResponse.StatusCode);
        using var one = JsonDocument.Parse(await oneResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(1, one.RootElement.GetProperty("userCount").GetInt32());
        using var unknownResponse = await administrator.Client.GetAsync("/api/admin/tenants/does-not-exist", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknownResponse.StatusCode);

        using var accessResponse = await administrator.Client.GetAsync(
            $"/api/admin/tenants/{tenantId}/access",
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, accessResponse.StatusCode);
        using var access = JsonDocument.Parse(await accessResponse.Content.ReadAsStringAsync(cancellationToken));
        var creatorAccess = Assert.Single(access.RootElement.GetProperty("users").EnumerateArray(), user =>
            user.GetProperty("userName").GetString() == administrator.UserName);
        Assert.True(creatorAccess.GetProperty("hasAccess").GetBoolean());
        Assert.Contains(creatorAccess.GetProperty("roles").EnumerateArray(), role =>
            role.GetString() == LariRoles.Administrator);

        using var login = factory.CreateClient();
        using var creatorLogin = await login.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId, identifier = administrator.UserName, password = Password },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, creatorLogin.StatusCode);

        using var rename = await administrator.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{tenantId}",
            new { displayName = "Renamed catalog journey" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        // The route id is normalised like the other tenant actions (trimmed, lower case): the same tenant answers in any case.
        using var renameUpper = await administrator.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{tenantId.ToUpperInvariant()}",
            new { displayName = "Renamed catalog journey" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, renameUpper.StatusCode);
        using var suspend = await administrator.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{tenantId}",
            new { status = "Suspended" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, suspend.StatusCode);
        using var suspendedOne = await administrator.Client.GetAsync($"/api/admin/tenants/{tenantId}", cancellationToken);
        using var suspendedBody = JsonDocument.Parse(await suspendedOne.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("Suspended", suspendedBody.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, suspendedBody.RootElement.GetProperty("userCount").GetInt32());

        using var suspendedLogin = await login.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId, identifier = administrator.UserName, password = Password },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, suspendedLogin.StatusCode);

        using var reactivate = await administrator.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{tenantId}",
            new { status = "Active" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, reactivate.StatusCode);
        using var deleteFirstTenant = await administrator.Client.DeleteAsync(
            $"/api/admin/tenants/{administrator.TenantId}",
            cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, deleteFirstTenant.StatusCode);

        using var delete = await administrator.Client.DeleteAsync(
            $"/api/admin/tenants/{tenantId}",
            cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        using var deletedOne = await administrator.Client.GetAsync($"/api/admin/tenants/{tenantId}", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, deletedOne.StatusCode);
        using var deletedLogin = await login.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId, identifier = administrator.UserName, password = Password },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, deletedLogin.StatusCode);
    }

    [Fact]
    public async Task ConcurrentTenantCreationReturnsOneConflictAndProvisionsAccessOnce()
    {
        await using var factory = new CoreApiFactory();
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var tenantId = $"concurrent-catalog-{Guid.NewGuid():N}";
        using var profileResponse = await administrator.Client.GetAsync("/api/auth/me", cancellationToken);
        using var profile = JsonDocument.Parse(await profileResponse.Content.ReadAsStringAsync(cancellationToken));
        var userId = profile.RootElement.GetProperty("userId").GetString()!;
        var createBody = new { tenantId, displayName = "Concurrent tenant" };

        var responses = await Task.WhenAll(
            administrator.Client.PostAsJsonAsync("/api/admin/tenants", createBody, cancellationToken),
            administrator.Client.PostAsJsonAsync("/api/admin/tenants", createBody, cancellationToken));
        try
        {
            Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
            Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }

        var memberships = factory.Services.GetRequiredService<ITenantMembershipStore>();
        var membership = await memberships.GetAsync(userId, tenantId, cancellationToken);
        Assert.NotNull(membership);
        Assert.Contains(BuiltInAccessProfiles.AdministratorId, membership!.ProfileIds);
        Assert.Contains(LariPermissions.TenantsManage, membership.Permissions);

        var audit = factory.Services.GetRequiredService<ISecurityAuditStore>();
        var entries = await audit.ListAsync(tenantId, userId: null, limit: 100, cancellationToken);
        Assert.Single(entries, entry => entry.Action == SecurityAuditAction.TenantCreated);
    }

    [Fact]
    public async Task SettingsAndContextWritesPersistForOneTenantAndInvalidOAuthDoesNotPersist()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Authentication:Google:ClientId"] = "",
                ["Authentication:Google:ClientSecret"] = "",
                ["Authentication:GitHub:ClientId"] = "",
                ["Authentication:GitHub:ClientSecret"] = ""
            }
        };
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var settingsBeforeAResponse = await tenantA.Client.GetAsync("/api/admin/settings", cancellationToken);
        using var settingsBeforeBResponse = await tenantB.Client.GetAsync("/api/admin/settings", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, settingsBeforeAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, settingsBeforeBResponse.StatusCode);
        using var settingsBeforeA = JsonDocument.Parse(
            await settingsBeforeAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var settingsBeforeB = JsonDocument.Parse(
            await settingsBeforeBResponse.Content.ReadAsStringAsync(cancellationToken));
        var initialSelfRegistrationA = settingsBeforeA.RootElement.GetProperty("selfRegistrationEnabled").GetBoolean();
        var initialSelfRegistrationB = settingsBeforeB.RootElement.GetProperty("selfRegistrationEnabled").GetBoolean();

        var requestedContext = new
        {
            enabled = false,
            includeRoutingCatalog = false,
            includeRagCollections = true,
            includeWorkspaceInventory = false,
            includeRetrievalGuidance = true
        };
        using var updateContext = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/context-settings", requestedContext, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateContext.StatusCode);
        using var contextAResponse = await tenantA.Client.GetAsync("/api/admin/context-settings", cancellationToken);
        using var contextBResponse = await tenantB.Client.GetAsync("/api/admin/context-settings", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, contextAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, contextBResponse.StatusCode);
        using var contextA = JsonDocument.Parse(await contextAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var contextB = JsonDocument.Parse(await contextBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.False(contextA.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(contextA.RootElement.GetProperty("includeRoutingCatalog").GetBoolean());
        Assert.True(contextB.RootElement.GetProperty("enabled").GetBoolean());
        Assert.True(contextB.RootElement.GetProperty("includeRoutingCatalog").GetBoolean());

        using var updateSettings = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/settings",
            new
            {
                selfRegistrationEnabled = !initialSelfRegistrationA,
                passwordRegistrationEnabled = false,
                googleAuthenticationEnabled = false,
                gitHubAuthenticationEnabled = false,
                defaultProfileIds = new[] { "viewer" }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateSettings.StatusCode);

        using var invalidOAuthSettings = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/settings",
            new
            {
                selfRegistrationEnabled = true,
                passwordRegistrationEnabled = true,
                googleAuthenticationEnabled = true,
                gitHubAuthenticationEnabled = false,
                defaultProfileIds = new[] { "administrator" }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidOAuthSettings.StatusCode);
        await AssertMessageErrorAsync(invalidOAuthSettings, cancellationToken);

        using var malformedSettings = await tenantA.Client.PutAsync(
            "/api/admin/settings",
            new StringContent(
                "{\"selfRegistrationEnabled\":\"not-a-boolean\"}",
                Encoding.UTF8,
                "application/json"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, malformedSettings.StatusCode);
        Assert.Equal(
            "application/problem+json",
            malformedSettings.Content.Headers.ContentType?.MediaType);
        using var bindingProblem = JsonDocument.Parse(
            await malformedSettings.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(400, bindingProblem.RootElement.GetProperty("status").GetInt32());

        using var settingsAfterAResponse = await tenantA.Client.GetAsync("/api/admin/settings", cancellationToken);
        using var settingsAfterBResponse = await tenantB.Client.GetAsync("/api/admin/settings", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, settingsAfterAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, settingsAfterBResponse.StatusCode);
        using var settingsAfterA = JsonDocument.Parse(
            await settingsAfterAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var settingsAfterB = JsonDocument.Parse(
            await settingsAfterBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(!initialSelfRegistrationA,
            settingsAfterA.RootElement.GetProperty("selfRegistrationEnabled").GetBoolean());
        Assert.False(settingsAfterA.RootElement.GetProperty("googleAuthenticationEnabled").GetBoolean());
        Assert.Equal(initialSelfRegistrationB,
            settingsAfterB.RootElement.GetProperty("selfRegistrationEnabled").GetBoolean());
        using var contextRetainedBySettingsResponse = await tenantA.Client.GetAsync(
            "/api/admin/context-settings", cancellationToken);
        using var contextRetainedBySettings = JsonDocument.Parse(
            await contextRetainedBySettingsResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.False(contextRetainedBySettings.RootElement.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task MemoryPoliciesValidateWritesAndRemainTenantScoped()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var baselineMemoryBResponse = await tenantB.Client.GetAsync(
            "/api/admin/memory-policy", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, baselineMemoryBResponse.StatusCode);
        using var baselineMemoryB = JsonDocument.Parse(
            await baselineMemoryBResponse.Content.ReadAsStringAsync(cancellationToken));
        var baselineRetentionB = baselineMemoryB.RootElement.GetProperty("retentionDays").ValueKind;

        using var invalidMemory = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/memory-policy", new { isEnabled = true, retentionDays = 0 }, cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidMemory.StatusCode);
        await AssertMessageErrorAsync(invalidMemory, cancellationToken);
        using var updateMemoryA = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/memory-policy", new { isEnabled = true, retentionDays = 21 }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateMemoryA.StatusCode);
        using var memoryAResponse = await tenantA.Client.GetAsync("/api/admin/memory-policy", cancellationToken);
        using var memoryBResponse = await tenantB.Client.GetAsync("/api/admin/memory-policy", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, memoryAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, memoryBResponse.StatusCode);
        using var memoryA = JsonDocument.Parse(await memoryAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var memoryB = JsonDocument.Parse(await memoryBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(tenantA.TenantId, memoryA.RootElement.GetProperty("tenantId").GetString());
        Assert.Equal(21, memoryA.RootElement.GetProperty("retentionDays").GetInt32());
        Assert.Equal(tenantB.TenantId, memoryB.RootElement.GetProperty("tenantId").GetString());
        Assert.Equal(baselineRetentionB, memoryB.RootElement.GetProperty("retentionDays").ValueKind);

        using var invalidRanking = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/memory/ranking-policy",
            new
            {
                strategy = "WeightedFusion",
                topKPerBackend = 12,
                finalTopK = 51,
                minScore = 0.25,
                recencyHalfLifeHours = 36,
                importanceWeight = 0.4,
                enableCrossEncoderRerank = false,
                rerankModelId = (string?)null,
                autoInjectIntoContext = true,
                autoInjectTokenBudget = 900
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidRanking.StatusCode);
        await AssertMessageErrorAsync(invalidRanking, cancellationToken);
        using var updateRankingA = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/memory/ranking-policy",
            new
            {
                strategy = "WeightedFusion",
                topKPerBackend = 12,
                finalTopK = 6,
                minScore = 0.25,
                recencyHalfLifeHours = 36,
                importanceWeight = 0.4,
                enableCrossEncoderRerank = false,
                rerankModelId = (string?)null,
                autoInjectIntoContext = true,
                autoInjectTokenBudget = 900
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateRankingA.StatusCode);

        using var rankingAResponse = await tenantA.Client.GetAsync(
            "/api/admin/memory/ranking-policy", cancellationToken);
        using var rankingBResponse = await tenantB.Client.GetAsync(
            "/api/admin/memory/ranking-policy", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, rankingAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, rankingBResponse.StatusCode);
        using var rankingA = JsonDocument.Parse(await rankingAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var rankingB = JsonDocument.Parse(await rankingBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("WeightedFusion", rankingA.RootElement.GetProperty("strategy").GetString());
        Assert.Equal(6, rankingA.RootElement.GetProperty("finalTopK").GetInt32());
        Assert.Equal(tenantB.TenantId, rankingB.RootElement.GetProperty("tenantId").GetString());
        Assert.NotEqual("WeightedFusion", rankingB.RootElement.GetProperty("strategy").GetString());
    }

    [Fact]
    public async Task UserAccessWriteUpdatesMembershipAndRejectsForeignTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;
        var userName = $"admin-write-{Guid.NewGuid():N}"[..32];

        using var createUser = await tenantA.Client.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = Password,
                profileIds = new[] { BuiltInAccessProfiles.ViewerId }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, createUser.StatusCode);

        using var usersAResponse = await tenantA.Client.GetAsync("/api/admin/users", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, usersAResponse.StatusCode);
        using var usersA = JsonDocument.Parse(await usersAResponse.Content.ReadAsStringAsync(cancellationToken));
        var target = Assert.Single(usersA.RootElement.EnumerateArray(), profile =>
            profile.GetProperty("userName").GetString() == userName);
        var userId = target.GetProperty("userId").GetString()!;

        using var updateAccess = await tenantA.Client.PutAsJsonAsync(
            $"/api/admin/users/{userId}",
            new
            {
                isActive = false,
                profileIds = new[] { BuiltInAccessProfiles.AdministratorId }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateAccess.StatusCode);

        using var foreignUpdate = await tenantB.Client.PutAsJsonAsync(
            $"/api/admin/users/{userId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.ViewerId } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignUpdate.StatusCode);

        using var updatedUsersResponse = await tenantA.Client.GetAsync("/api/admin/users", cancellationToken);
        using var tenantBUsersResponse = await tenantB.Client.GetAsync("/api/admin/users", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updatedUsersResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, tenantBUsersResponse.StatusCode);
        using var updatedUsers = JsonDocument.Parse(
            await updatedUsersResponse.Content.ReadAsStringAsync(cancellationToken));
        using var tenantBUsers = JsonDocument.Parse(
            await tenantBUsersResponse.Content.ReadAsStringAsync(cancellationToken));
        var updatedProfile = Assert.Single(updatedUsers.RootElement.EnumerateArray(), profile =>
            profile.GetProperty("userId").GetString() == userId);
        Assert.False(updatedProfile.GetProperty("isActive").GetBoolean());
        Assert.Contains(LariRoles.Administrator,
            updatedProfile.GetProperty("roles").EnumerateArray().Select(role => role.GetString()));
        Assert.DoesNotContain(tenantBUsers.RootElement.EnumerateArray(), profile =>
            profile.GetProperty("userId").GetString() == userId);

        using var loginClient = factory.CreateClient();
        using var disabledLogin = await loginClient.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId = tenantA.TenantId, identifier = userName, password = Password },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, disabledLogin.StatusCode);
    }

    [Fact]
    public async Task BudgetCrudValidatesWritesAndIsScopedToTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;
        var budgetsUrl = "/api/admin/budgets";

        using var invalidBudget = await tenantA.Client.PostAsJsonAsync(
            budgetsUrl,
            new
            {
                userId = (string?)null,
                limitType = "Currency",
                limit = 0m,
                period = "Monthly",
                alertThreshold = 0.8m,
                isActive = true,
                currency = "USD"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidBudget.StatusCode);
        await AssertMessageErrorAsync(invalidBudget, cancellationToken);

        foreach (var invalid in new object[]
        {
            new { userId = (string?)null, limitType = 7, limit = 10m, period = "Monthly", alertThreshold = 0.8m, isActive = true, currency = "USD" },
            new { userId = (string?)null, limitType = "Currency", limit = 10m, period = 9, alertThreshold = 0.8m, isActive = true, currency = "USD" }
        })
        {
            using var undefinedEnum = await tenantA.Client.PostAsJsonAsync(budgetsUrl, invalid, cancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, undefinedEnum.StatusCode);
            await AssertMessageErrorAsync(undefinedEnum, cancellationToken);
        }

        using var createBudget = await tenantA.Client.PostAsJsonAsync(
            budgetsUrl,
            new
            {
                userId = (string?)null,
                limitType = "Currency",
                limit = 250m,
                period = "Monthly",
                alertThreshold = 0.8m,
                isActive = true,
                currency = "USD"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createBudget.StatusCode);
        using var created = JsonDocument.Parse(await createBudget.Content.ReadAsStringAsync(cancellationToken));
        var budgetId = created.RootElement.GetProperty("id").GetGuid();

        using var budgetsAResponse = await tenantA.Client.GetAsync(budgetsUrl, cancellationToken);
        using var budgetsBResponse = await tenantB.Client.GetAsync(budgetsUrl, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, budgetsAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, budgetsBResponse.StatusCode);
        using var budgetsA = JsonDocument.Parse(await budgetsAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var budgetsB = JsonDocument.Parse(await budgetsBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Contains(budgetsA.RootElement.EnumerateArray(), budget =>
            budget.GetProperty("id").GetGuid() == budgetId);
        Assert.DoesNotContain(budgetsB.RootElement.EnumerateArray(), budget =>
            budget.GetProperty("id").GetGuid() == budgetId);

        using var updateAsForeignTenant = await tenantB.Client.PutAsJsonAsync(
            $"{budgetsUrl}/{budgetId}",
            new
            {
                userId = (string?)null,
                limitType = "Currency",
                limit = 999m,
                period = "Monthly",
                alertThreshold = 0.8m,
                isActive = true,
                currency = "USD"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, updateAsForeignTenant.StatusCode);

        using var updateBudget = await tenantA.Client.PutAsJsonAsync(
            $"{budgetsUrl}/{budgetId}",
            new
            {
                userId = (string?)null,
                limitType = "Currency",
                limit = 400m,
                period = "Weekly",
                alertThreshold = 0.9m,
                isActive = true,
                currency = "USD"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateBudget.StatusCode);
        using var updatedBudget = JsonDocument.Parse(await updateBudget.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(400m, updatedBudget.RootElement.GetProperty("limit").GetDecimal());

        using var progressAResponse = await tenantA.Client.GetAsync(
            "/api/admin/budgets/progress", cancellationToken);
        using var progressBResponse = await tenantB.Client.GetAsync(
            "/api/admin/budgets/progress", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, progressAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, progressBResponse.StatusCode);
        using var progressA = JsonDocument.Parse(await progressAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var progressB = JsonDocument.Parse(await progressBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Contains(progressA.RootElement.GetProperty("budgets").EnumerateArray(), budget =>
            budget.GetProperty("budgetId").GetGuid() == budgetId);
        Assert.DoesNotContain(progressB.RootElement.GetProperty("budgets").EnumerateArray(), budget =>
            budget.GetProperty("budgetId").GetGuid() == budgetId);

        using var deleteBudget = await tenantA.Client.DeleteAsync($"{budgetsUrl}/{budgetId}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteBudget.StatusCode);
        using var missingBudget = await tenantA.Client.GetAsync(budgetsUrl, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, missingBudget.StatusCode);
        using var remainingBudgets = JsonDocument.Parse(
            await missingBudget.Content.ReadAsStringAsync(cancellationToken));
        Assert.DoesNotContain(remainingBudgets.RootElement.EnumerateArray(), budget =>
            budget.GetProperty("id").GetGuid() == budgetId);
    }

    [Fact]
    public async Task AgentLifecycleWritesAreTenantScopedAndResetRequiresAModuleDefault()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var enableProvider = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/modules/openrouter", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableProvider.StatusCode);
        var agentName = $"admin-agent-{Guid.NewGuid():N}";
        var agentId = Guid.Empty;

        using var createAgent = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/agents", AgentPayload(agentName, "Created by the admin mutation journey"), cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createAgent.StatusCode);
        DateTimeOffset createdAt;
        using (var created = JsonDocument.Parse(await createAgent.Content.ReadAsStringAsync(cancellationToken)))
        {
            agentId = created.RootElement.GetProperty("id").GetGuid();
            createdAt = created.RootElement.GetProperty("createdAt").GetDateTimeOffset();
        }

        using var resetCustomAgent = await tenantA.Client.PostAsync(
            $"/api/admin/agents/{agentId}/reset", null, cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, resetCustomAgent.StatusCode);

        using var foreignUpdate = await tenantB.Client.PutAsJsonAsync(
            $"/api/admin/agents/{agentId}", AgentPayload("foreign-update", "Must not mutate tenant A"), cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignUpdate.StatusCode);

        var updatedName = $"{agentName}-updated";
        using var updateAgent = await tenantA.Client.PutAsJsonAsync(
            $"/api/admin/agents/{agentId}", AgentPayload(updatedName, "Updated by the admin mutation journey"), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateAgent.StatusCode);
        using var updated = JsonDocument.Parse(await updateAgent.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(updatedName, updated.RootElement.GetProperty("name").GetString());
        // An update keeps the moment the agent was created.
        Assert.Equal(createdAt, updated.RootElement.GetProperty("createdAt").GetDateTimeOffset());
        // The store picks the current version by the latest CreatedAt: the new version must be later than the one it replaces,
        // while the agent keeps the moment it was first created.
        var registry = factory.Services.GetRequiredService<IAgentRegistry>();
        var current = await registry.GetAsync(new AgentId(agentId), tenantA.TenantId, cancellationToken: cancellationToken);
        Assert.NotNull(current);
        Assert.Equal(createdAt, current.OriginalCreatedAt);
        Assert.True(current.CreatedAt > createdAt, "the updated version must be newer than the one it replaces");

        using var agentsAResponse = await tenantA.Client.GetAsync("/api/admin/agents", cancellationToken);
        using var agentsBResponse = await tenantB.Client.GetAsync("/api/admin/agents", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, agentsAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, agentsBResponse.StatusCode);
        using var agentsA = JsonDocument.Parse(await agentsAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var agentsB = JsonDocument.Parse(await agentsBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Contains(agentsA.RootElement.EnumerateArray(), agent =>
            agent.GetProperty("id").GetGuid() == agentId
            && agent.GetProperty("name").GetString() == updatedName);
        Assert.DoesNotContain(agentsB.RootElement.EnumerateArray(), agent =>
            agent.GetProperty("id").GetGuid() == agentId);

        using var deleteAgent = await tenantA.Client.DeleteAsync(
            $"/api/admin/agents/{agentId}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteAgent.StatusCode);
        using var deletedAgain = await tenantA.Client.DeleteAsync(
            $"/api/admin/agents/{agentId}", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, deletedAgain.StatusCode);
        using var agentsAfterDeleteResponse = await tenantA.Client.GetAsync("/api/admin/agents", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, agentsAfterDeleteResponse.StatusCode);
        using var agentsAfterDelete = JsonDocument.Parse(
            await agentsAfterDeleteResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.DoesNotContain(agentsAfterDelete.RootElement.EnumerateArray(), agent =>
            agent.GetProperty("id").GetGuid() == agentId);
    }

    [Fact]
    public async Task ResetModuleAgentRestoresRegisteredDefaultOverHttpAndKeepsTenantIdentity()
    {
        var moduleHandler = new AdminAgentResetTestModuleHandler();
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services => services.AddSingleton<IModuleActivationHandler>(moduleHandler)
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var enableProvider = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/openrouter", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableProvider.StatusCode);
        var mutableAgents = factory.Services.GetRequiredService<IMutableAgentRegistry>();
        var defaultAgent = moduleHandler.GetDefaultAgents(tenant.TenantId).Single();
        var customizedAgent = defaultAgent with
        {
            SystemPrompt = "Tenant-specific prompt",
            ModelId = "tenant-custom-model",
            Temperature = 0.9f,
            IsEnabled = false
        };
        await mutableAgents.RegisterAsync(customizedAgent, cancellationToken);

        using var reset = await tenant.Client.PostAsync(
            $"/api/admin/agents/{customizedAgent.Id.Value}/reset", null, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        using var resetBody = JsonDocument.Parse(await reset.Content.ReadAsStringAsync(cancellationToken));
        var response = resetBody.RootElement;
        Assert.Equal(customizedAgent.Id.Value, response.GetProperty("id").GetGuid());
        Assert.Equal(tenant.TenantId, response.GetProperty("tenantId").GetString());
        Assert.Equal(defaultAgent.Name, response.GetProperty("name").GetString());
        Assert.Equal(defaultAgent.SystemPrompt, response.GetProperty("systemPrompt").GetString());
        Assert.Equal(defaultAgent.ModelId, response.GetProperty("modelId").GetString());
        Assert.Equal(defaultAgent.Temperature, response.GetProperty("temperature").GetSingle());
        Assert.False(response.GetProperty("isEnabled").GetBoolean());
        Assert.True(response.GetProperty("hasModuleDefault").GetBoolean());
        Assert.False(response.GetProperty("isCustomized").GetBoolean());

        var persisted = await mutableAgents.GetAsync(
            customizedAgent.Id, tenant.TenantId, cancellationToken: cancellationToken);
        Assert.NotNull(persisted);
        Assert.Equal(defaultAgent.SystemPrompt, persisted.SystemPrompt);
        Assert.Equal(defaultAgent.ModelId, persisted.ModelId);
        Assert.Equal(customizedAgent.Id, persisted.Id);
        Assert.Equal(tenant.TenantId, persisted.TenantId);
        Assert.False(persisted.IsEnabled);
    }

    [Fact]
    public async Task TenantScopedAdminToolCatalogOnlyListsToolsForEnabledTenantModule()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        const string moduleName = "admin-tool-tenant-scope-test";
        const string toolName = "admin_tenant_scope_probe";
        var cancellationToken = TestContext.Current.CancellationToken;

        var tools = factory.Services.GetRequiredService<InMemoryToolRegistry>();
        await tools.RegisterAsync(new AdminTenantScopeTestTool(), moduleName, cancellationToken);
        var enablement = factory.Services.GetRequiredService<IModuleEnablementStore>();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(
                tenantA.TenantId,
                moduleName,
                IsEnabled: true,
                UpdatedAt: DateTimeOffset.UtcNow,
                UpdatedBy: "admin-tool-tenant-scope-test"),
            cancellationToken);

        using var toolsAResponse = await tenantA.Client.GetAsync("/api/admin/tools", cancellationToken);
        using var toolsBResponse = await tenantB.Client.GetAsync("/api/admin/tools", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, toolsAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, toolsBResponse.StatusCode);
        using var toolsA = JsonDocument.Parse(await toolsAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var toolsB = JsonDocument.Parse(await toolsBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Contains(toolsA.RootElement.EnumerateArray(), tool =>
            tool.GetProperty("name").GetString() == toolName);
        Assert.DoesNotContain(toolsB.RootElement.EnumerateArray(), tool =>
            tool.GetProperty("name").GetString() == toolName);
    }

    [Fact]
    public async Task TenantScopedAdminAuditReadRoutesDoNotReturnOtherTenantsEntries()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;
        var timestamp = DateTimeOffset.UtcNow;
        var memoryAudit = factory.Services.GetRequiredService<IMemoryAuditStore>();
        var securityAudit = factory.Services.GetRequiredService<ISecurityAuditStore>();
        var memoryEntryA = new MemoryAuditEntry(
            Guid.NewGuid(), tenantA.TenantId, "user-a", MemoryAuditAction.Write, "tenant A", timestamp);
        var memoryEntryB = new MemoryAuditEntry(
            Guid.NewGuid(), tenantB.TenantId, "user-b", MemoryAuditAction.Write, "tenant B", timestamp);
        var securityEntryA = new SecurityAuditEntry(
            Guid.NewGuid(), tenantA.TenantId, "user-a", "identifier-a", SecurityAuditAction.LoginSucceeded, "tenant A", timestamp);
        var securityEntryB = new SecurityAuditEntry(
            Guid.NewGuid(), tenantB.TenantId, "user-b", "identifier-b", SecurityAuditAction.LoginSucceeded, "tenant B", timestamp);
        await memoryAudit.RecordAsync(memoryEntryA, cancellationToken);
        await memoryAudit.RecordAsync(memoryEntryB, cancellationToken);
        await securityAudit.RecordAsync(securityEntryA, cancellationToken);
        await securityAudit.RecordAsync(securityEntryB, cancellationToken);

        foreach (var (path, idA, idB) in new[]
        {
            ("/api/admin/memory-policy/audit", memoryEntryA.Id, memoryEntryB.Id),
            ("/api/admin/security-audit", securityEntryA.Id, securityEntryB.Id)
        })
        {
            using var responseA = await tenantA.Client.GetAsync(path, cancellationToken);
            using var responseB = await tenantB.Client.GetAsync(path, cancellationToken);
            Assert.Equal(HttpStatusCode.OK, responseA.StatusCode);
            Assert.Equal(HttpStatusCode.OK, responseB.StatusCode);
            using var entriesA = JsonDocument.Parse(await responseA.Content.ReadAsStringAsync(cancellationToken));
            using var entriesB = JsonDocument.Parse(await responseB.Content.ReadAsStringAsync(cancellationToken));
            Assert.Contains(entriesA.RootElement.EnumerateArray(), entry =>
                entry.GetProperty("id").GetGuid() == idA);
            Assert.DoesNotContain(entriesA.RootElement.EnumerateArray(), entry =>
                entry.GetProperty("id").GetGuid() == idB);
            Assert.Contains(entriesB.RootElement.EnumerateArray(), entry =>
                entry.GetProperty("id").GetGuid() == idB);
            Assert.DoesNotContain(entriesB.RootElement.EnumerateArray(), entry =>
                entry.GetProperty("id").GetGuid() == idA);
        }
    }

    [Fact]
    public async Task SecurityAuditPagesSayHowManyEntriesTheFilterMatches()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var audit = factory.Services.GetRequiredService<ISecurityAuditStore>();
        for (var index = 0; index < 5; index++)
        {
            await audit.RecordAsync(new SecurityAuditEntry(
                Guid.NewGuid(), tenant.TenantId, index < 3 ? "counted-user" : "other-user", "identifier",
                SecurityAuditAction.LoginSucceeded, "entry", DateTimeOffset.UtcNow.AddSeconds(index)), cancellationToken);
        }

        using var first = await tenant.Client.GetAsync("/api/admin/security-audit?limit=2&userId=counted-user", cancellationToken);
        Assert.Equal("3", first.Headers.GetValues("X-Lari-Total-Count").Single());
        var cursor = first.Headers.GetValues("X-Lari-Next-Cursor").Single();
        using var second = await tenant.Client.GetAsync(
            $"/api/admin/security-audit?limit=2&userId=counted-user&cursor={Uri.EscapeDataString(cursor)}", cancellationToken);
        Assert.Equal("3", second.Headers.GetValues("X-Lari-Total-Count").Single());

        // An old event outside the first page is found by day, kind and text, and the total counts the matches.
        var old = new SecurityAuditEntry(
            Guid.NewGuid(), tenant.TenantId, "other-user", "identifier", SecurityAuditAction.TenantSuspended, "old hold",
            new DateTimeOffset(2020, 3, 5, 12, 0, 0, TimeSpan.Zero));
        await audit.RecordAsync(old, cancellationToken);
        foreach (var query in new[]
        {
            "from=2020-03-05T00:00:00Z&before=2020-03-06T00:00:00Z",
            "action=TenantSuspended",
            "q=HOLD",
            "q=suspenso&textAction=TenantSuspended",
            "excludeSignIns=true"
        })
        {
            using var found = await tenant.Client.GetAsync($"/api/admin/security-audit?limit=2&{query}", cancellationToken);
            Assert.Equal(HttpStatusCode.OK, found.StatusCode);
            using var entries = JsonDocument.Parse(await found.Content.ReadAsStringAsync(cancellationToken));
            Assert.Contains(entries.RootElement.EnumerateArray(), entry => entry.GetProperty("id").GetGuid() == old.Id);
            Assert.DoesNotContain(entries.RootElement.EnumerateArray(), entry => entry.GetProperty("detail").GetString() == "entry");
        }
    }

    [Theory]
    [InlineData("/api/admin/memory-policy/audit")]
    [InlineData("/api/admin/security-audit")]
    public async Task AuditPagesWalkEveryEntryOnceByCursor_AndRefuseABadCursor(string path)
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var tied = DateTimeOffset.UtcNow;
        var memoryAudit = factory.Services.GetRequiredService<IMemoryAuditStore>();
        var securityAudit = factory.Services.GetRequiredService<ISecurityAuditStore>();
        var expected = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            var id = Guid.NewGuid();
            var at = index < 3 ? tied : tied.AddMinutes(-1);
            expected.Add(id);
            await memoryAudit.RecordAsync(new MemoryAuditEntry(id, tenant.TenantId, "user-a", MemoryAuditAction.Write, "entry", at), cancellationToken);
            await securityAudit.RecordAsync(new SecurityAuditEntry(id, tenant.TenantId, "user-a", "identifier-a", SecurityAuditAction.LoginSucceeded, "entry", at), cancellationToken);
        }

        var seen = new List<Guid>();
        string? cursor = null;
        string? lastCursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var url = cursor is null ? $"{path}?limit=2&userId=user-a" : $"{path}?limit=2&userId=user-a&cursor={Uri.EscapeDataString(cursor)}";
            using var response = await tenant.Client.GetAsync(url, cancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            seen.AddRange(page.RootElement.EnumerateArray().Select(entry => entry.GetProperty("id").GetGuid()));
            if (!response.Headers.TryGetValues("X-Lari-Next-Cursor", out var next))
            {
                Assert.Equal("false", response.Headers.GetValues("X-Lari-Has-More").Single());
                break;
            }

            cursor = next.Single();
            lastCursor = cursor;
        }

        Assert.Equal(expected.Order(), seen.Order());
        Assert.Equal(expected.Count, seen.Distinct().Count());
        using var bad = await tenant.Client.GetAsync($"{path}?cursor=nope", cancellationToken);
        using var mixed = await tenant.Client.GetAsync($"{path}?cursor={Uri.EscapeDataString(lastCursor!)}&offset=1", cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
    }

    [Theory]
    [InlineData("/api/admin/memory-policy/audit")]
    [InlineData("/api/admin/security-audit")]
    public async Task AuditPagesRefuseAnOffsetThatWouldReadMoreThanFiveThousandEntries(string path)
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var within = await tenant.Client.GetAsync($"{path}?offset=4000&limit=500", cancellationToken);
        using var beyond = await tenant.Client.GetAsync($"{path}?offset=4500&limit=500", cancellationToken);

        Assert.Equal(HttpStatusCode.OK, within.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, beyond.StatusCode);
    }

    [Fact]
    public async Task TenantScopedAdminUsageAnalyticsOnlyAggregatesTheLedgerAndSessionsOfTheCurrentTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = factory.Services.GetRequiredService<IChatSessionStore>();
        var ledger = factory.Services.GetRequiredService<IEmbeddingUsageStore>();
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        async Task SeedAsync(string tenantId, string user, int tokens, decimal cost)
        {
            await sessionStore.UpsertAsync(new ChatSession(Guid.NewGuid(), tenantId, createdAt, user), cancellationToken);
            await ledger.RecordAsync(
                new EmbeddingUsageRecord(Guid.NewGuid(), tenantId, EmbeddingUsagePurpose.ChatCompletion, tokens, UserId: user, Cost: cost, Currency: "USD", Timestamp: createdAt),
                cancellationToken);
        }

        await SeedAsync(tenantA.TenantId, "usage-a", 15, 1.25m);
        await SeedAsync(tenantB.TenantId, "usage-b-1", 30, 2.50m);
        await SeedAsync(tenantB.TenantId, "usage-b-2", 45, 3.75m);

        using var reportAResponse = await tenantA.Client.GetAsync(
            "/api/admin/analytics/usage", cancellationToken);
        using var reportBResponse = await tenantB.Client.GetAsync(
            "/api/admin/analytics/usage", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, reportAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, reportBResponse.StatusCode);
        using var reportA = JsonDocument.Parse(await reportAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var reportB = JsonDocument.Parse(await reportBResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(1, reportA.RootElement.GetProperty("sessionCount").GetInt32());
        Assert.Equal(15, reportA.RootElement.GetProperty("totalTokens").GetInt64());
        Assert.Equal(1.25m, reportA.RootElement.GetProperty("totalCost").GetDecimal());
        Assert.Equal(2, reportB.RootElement.GetProperty("sessionCount").GetInt32());
        Assert.Equal(75, reportB.RootElement.GetProperty("totalTokens").GetInt64());
        Assert.Equal(6.25m, reportB.RootElement.GetProperty("totalCost").GetDecimal());
        Assert.Equal(0, reportB.RootElement.GetProperty("rolledDays").GetInt32());
        Assert.True(reportB.RootElement.GetProperty("rawDays").GetInt32() > 0);
    }

    [Fact]
    public async Task TheUsageReportNamesAnAgentByItsCurrentNameThenBySnapshotAsDeletedAndNeverByTheBareId()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var ledger = factory.Services.GetRequiredService<IEmbeddingUsageStore>();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        using (var enableProvider = await tenant.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, cancellationToken))
            Assert.Equal(HttpStatusCode.OK, enableProvider.StatusCode);
        var names = new Dictionary<Guid, string>();
        async Task<Guid> CreateAsync(string name)
        {
            using var response = await tenant.Client.PostAsJsonAsync("/api/admin/agents", AgentPayload(name, "usage names journey"), cancellationToken);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var id = created.RootElement.GetProperty("id").GetGuid();
            names[id] = name;
            return id;
        }

        async Task WriteAsync(string? agentId, string? snapshot)
            => await ledger.RecordAsync(
                new EmbeddingUsageRecord(Guid.NewGuid(), tenant.TenantId, EmbeddingUsagePurpose.ChatCompletion, 10, UserId: "u", AgentId: agentId, Model: "m", Cost: 0.5m, Currency: "USD", Timestamp: at, Executor: "lari", AgentName: snapshot),
                cancellationToken);

        var kept = await CreateAsync($"kept-{Guid.NewGuid():N}");
        var transient = await CreateAsync($"lari-demo-tmp-{Guid.NewGuid():N}");
        var renamed = await CreateAsync($"before-{Guid.NewGuid():N}");
        var unnamed = await CreateAsync($"unnamed-{Guid.NewGuid():N}");
        var keptName = names[kept];
        var transientName = names[transient];
        await WriteAsync(kept.ToString(), keptName);
        await WriteAsync(transient.ToString(), transientName);
        await WriteAsync(renamed.ToString(), "old snapshot name");
        await WriteAsync(unnamed.ToString(), null);
        using (var rename = await tenant.Client.PutAsJsonAsync($"/api/admin/agents/{renamed}", AgentPayload("renamed-now", "usage names journey"), cancellationToken))
            Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        using (var delete = await tenant.Client.DeleteAsync($"/api/admin/agents/{transient}", cancellationToken))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        var ghost = Guid.NewGuid();
        await WriteAsync(ghost.ToString(), null);
        using (var delete = await tenant.Client.DeleteAsync($"/api/admin/agents/{unnamed}", cancellationToken))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        using var report = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/admin/analytics/usage", cancellationToken));
        (string? Name, bool Deleted) Label(Guid id)
        {
            var row = report.RootElement.GetProperty("byAgent").EnumerateArray().Single(item => item.GetProperty("agentId").GetString() == id.ToString());
            return (row.TryGetProperty("agentName", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null, row.GetProperty("deleted").GetBoolean());
        }

        Assert.Equal((keptName, false), Label(kept));
        Assert.Equal((transientName, true), Label(transient));          // deleted: the snapshot, flagged
        Assert.Equal(("renamed-now", false), Label(renamed));            // renamed: follows the agent store
        Assert.Equal((null, true), Label(unnamed));                      // deleted and never named: no name, never the id
        Assert.Equal((null, true), Label(ghost));
        var execution = report.RootElement.GetProperty("byExecution").EnumerateArray().Single(item => item.GetProperty("agentId").GetString() == transient.ToString());
        Assert.Equal(transientName, execution.GetProperty("agentName").GetString());
        Assert.True(execution.GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task TheUsageReportTakesASourceAndTheRollupsHaveAStatusRoute()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var raw = await tenant.Client.GetAsync("/api/admin/analytics/usage?source=raw", cancellationToken);
        using var auto = await tenant.Client.GetAsync("/api/admin/analytics/usage?source=auto", cancellationToken);
        using var bogus = await tenant.Client.GetAsync("/api/admin/analytics/usage?source=cache", cancellationToken);
        using var status = await tenant.Client.GetAsync("/api/admin/analytics/usage/rollups", cancellationToken);
        using var tooLong = await tenant.Client.PostAsJsonAsync(
            "/api/admin/analytics/usage/rollups/recompute", new { since = "2024-01-01", until = "2026-01-01" }, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        Assert.Equal(HttpStatusCode.OK, auto.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, bogus.StatusCode);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        using var document = JsonDocument.Parse(await status.Content.ReadAsStringAsync(cancellationToken));
        Assert.False(document.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(document.RootElement.GetProperty("storeAvailable").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [Fact]
    public async Task AdminReadRoutesUseTheirDocumentedDefaultsWhenOptionalCollaboratorsAreNotRegistered()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
            {
                services.RemoveAll<ModuleAgentCustomizationService>();
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var usersResponse = await tenant.Client.GetAsync("/api/admin/users", cancellationToken);
        using var agentsResponse = await tenant.Client.GetAsync("/api/admin/agents", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, usersResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, agentsResponse.StatusCode);
        using var users = JsonDocument.Parse(await usersResponse.Content.ReadAsStringAsync(cancellationToken));
        using var agents = JsonDocument.Parse(await agentsResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.NotEmpty(users.RootElement.EnumerateArray());
        Assert.All(agents.RootElement.EnumerateArray(), agent =>
            Assert.False(agent.GetProperty("hasModuleDefault").GetBoolean()));
    }

    private static object AgentPayload(string name, string description)
        => new
        {
            name,
            description,
            systemPrompt = "You are a deterministic test agent.",
            chatClientName = "openrouter",
            modelId = "openai/gpt-4o-mini",
            temperature = 0.5,
            topP = 1.0,
            topK = 40,
            maxOutputTokens = 512,
            isEnabled = true,
            toolNames = Array.Empty<string>(),
            knowledgeBases = Array.Empty<string>(),
            tags = new[] { "admin-mutation-test" }
        };

    private static async Task AssertMessageErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        using var error = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken));
        Assert.True(error.RootElement.TryGetProperty("message", out var message));
        Assert.Equal(JsonValueKind.String, message.ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(message.GetString()));
    }

    private sealed class AdminAgentResetTestModuleHandler : IModuleActivationHandler
    {
        public string ModuleName => "admin-agent-reset-test-module";

        public Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public IReadOnlyList<AgentDefinition> GetDefaultAgents(string tenantId)
            =>
            [
                AgentDefinitions.CreateDefault(
                    "Admin Reset Test Agent",
                    "Library-owned agent default",
                    systemPrompt: "Library default prompt",
                    chatClientName: "openrouter",
                    modelId: "library-default-model",
                    kind: AgentKind.Module,
                    ownerModule: ModuleName,
                    tenantId: tenantId) with
                {
                    Temperature = 0.25f
                }
            ];
    }

    private sealed class AdminTenantScopeTestTool
    {
        [ToolName("admin_tenant_scope_probe")]
        public string Probe() => "test";
    }

    private static async Task<HttpClient> CreateUserAsync(
        CoreApiFactory factory,
        HttpClient administrator,
        string tenantId,
        string namePrefix,
        IReadOnlyList<string> roles,
        IReadOnlyList<string> permissions)
    {
        var userName = $"{namePrefix}-{Guid.NewGuid():N}"[..32];
        using var create = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = Password,
                profileIds = roles.Select(role => role.ToLowerInvariant()).ToArray()
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        if (permissions.Count > 0)
        {
            using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var newUserId = created.RootElement.GetProperty("userId").GetString();
            using var grant = await administrator.PutAsJsonAsync(
                $"/api/admin/tenants/{tenantId}/access/{newUserId}",
                new { isActive = true, profileIds = roles.Select(role => role.ToLowerInvariant()).ToArray(), permissions },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, grant.StatusCode);
        }

        var client = factory.CreateClient();
        try
        {
            using var login = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId, identifier = userName, password = Password },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var payload = JsonDocument.Parse(await login.Content.ReadAsStringAsync(
                TestContext.Current.CancellationToken));
            var token = payload.RootElement.GetProperty("accessToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static (string Method, string Path)[] GetAdminControllerRoutes()
    {
        var prefix = typeof(AdminController).GetCustomAttribute<RouteAttribute>()?.Template
            ?? throw new InvalidOperationException("AdminController route prefix is missing.");
        return typeof(AdminController)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .SelectMany(method => method.GetCustomAttributes<HttpMethodAttribute>()
                .Select(attribute => (
                    Method: attribute.HttpMethods.Single(),
                    Template: attribute.Template ?? string.Empty)))
            .Select(route => (route.Method, Path: SubstituteRouteParameters(
                $"/{prefix.Trim('/')}/{route.Template.Trim('/')}")))
            .OrderBy(route => route.Path, StringComparer.Ordinal)
            .ThenBy(route => route.Method, StringComparer.Ordinal)
            .ToArray();
    }

    private static (string Method, string Path)[] GetAllAdminEndpointRoutes(CoreApiFactory factory)
    {
        var routes = new List<(string Method, string Path)>();
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>()
            .Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText is { } template
                && template.TrimStart('/').StartsWith("api/admin/", StringComparison.OrdinalIgnoreCase));

        foreach (var endpoint in endpoints)
        {
            var template = endpoint.RoutePattern.RawText!;
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
            if (methods is null)
            {
                continue;
            }

            foreach (var method in methods)
            {
                routes.Add((
                    method,
                    SubstituteRouteParameters($"/{template.TrimStart('/')}")));
            }
        }

        return routes
            .Distinct()
            .OrderBy(route => route.Path, StringComparer.Ordinal)
            .ThenBy(route => route.Method, StringComparer.Ordinal)
            .ToArray();
    }

    private static string SubstituteRouteParameters(string template)
        => Regex.Replace(template, "\\{([^}:]+)(?::[^}]+)?\\}", match =>
            match.Groups[1].Value.Equals("userId", StringComparison.OrdinalIgnoreCase)
                ? "missing-user"
                : match.Value.Contains(":guid", StringComparison.OrdinalIgnoreCase)
                    ? Guid.Empty.ToString()
                    : match.Value.Contains(":int", StringComparison.OrdinalIgnoreCase)
                        ? "1"
                        : "route-probe");

    private static HttpRequestMessage CreateRequest(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PUT" or "PATCH")
        {
            request.Content = JsonContent.Create(new { });
        }

        return request;
    }
}
