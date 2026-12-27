using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

/// <summary>The administrator view of the memories of a tenant: browse with filters, delete one, delete several.</summary>
public sealed class UserMemoriesBrowseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class NoopBackend : IMemoryBackend
    {
        public string BackendName => "noop";
        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;
        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);
        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed record Fixture(IMemoryService Service, InMemoryMemoryAuditStore Audit, Dictionary<string, string> Ids);

    private static async Task<Fixture> CreateAsync()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new NoopBackend()], auditStore: audit);
        var ids = new Dictionary<string, string>();
        foreach (var (key, tenant, user, text, session) in new[]
        {
            ("a", "t", "u1", "likes green tea", "s1"),
            ("b", "t", "u1", "lives in Lisbon", "s2"),
            ("c", "t", "u2", "prefers email", "s1"),
            ("x", "other", "u1", "other tenant secret", "s9")
        })
        {
            var saved = await service.SaveAsync(tenant, user, new SaveMemoryCommand(text, session, "run-" + key, "general", 3, "r"), cancellationToken: Ct);
            ids[key] = saved.Id;
        }

        return new Fixture(service, audit, ids);
    }

    private static UserMemoriesController Controller(Fixture f, string tenant, string user, bool admin)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, tenant) };
        if (admin) claims.AddRange(TestAccess.Administrator());
        return new UserMemoriesController(f.Service, f.Audit, new Lari.AI.Runtime.Identity.Infrastructure.InMemory.InMemorySecurityAuditStore())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
    }

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static Task<IActionResult> Browse(
        UserMemoriesController c, string? user = null, string? session = null, string? q = null, int limit = 25, int offset = 0, Guid? agent = null)
        => c.Browse(user, agent, session, null, null, null, q, null, null, limit, offset, Ct);

    [Fact]
    public async Task Browse_AdministratorSeesEveryUserOfTheirTenantOnly()
    {
        var f = await CreateAsync();
        var body = Body(await Browse(Controller(f, "t", "boss", admin: true)));

        Assert.Equal(3, body.GetProperty("total").GetInt32());
        var users = body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("userId").GetString()).ToHashSet();
        Assert.Equal(["u1", "u2"], users.Order());
        Assert.DoesNotContain("other tenant secret", body.GetRawText());
    }

    [Fact]
    public async Task Browse_NonAdministratorIsForbidden()
    {
        var f = await CreateAsync();
        var result = await Browse(Controller(f, "t", "u1", admin: false));

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    [Fact]
    public async Task Browse_FiltersByUserSessionAndText_AndPages()
    {
        var f = await CreateAsync();
        var admin = Controller(f, "t", "boss", admin: true);

        Assert.Equal(2, Body(await Browse(admin, user: "u1")).GetProperty("total").GetInt32());
        Assert.Equal(2, Body(await Browse(admin, session: "s1")).GetProperty("total").GetInt32());
        var lisbon = Body(await Browse(admin, q: "LISBON"));
        Assert.Equal(1, lisbon.GetProperty("total").GetInt32());
        Assert.Equal(f.Ids["b"], lisbon.GetProperty("items")[0].GetProperty("id").GetString());
        var page = Body(await Browse(admin, limit: 1, offset: 1));
        Assert.Equal(3, page.GetProperty("total").GetInt32());
        Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.IsType<BadRequestObjectResult>(await Browse(admin, limit: 0));
    }

    [Fact]
    public async Task Browse_AndList_ShowTheCategoryAndTiersOfAMemory_AndFilterByThem()
    {
        var f = await CreateAsync();
        var preference = await f.Service.SaveAsync(
            "t", "u1", new SaveMemoryCommand("prefers dark mode", "s3", "run-p", "preference", 4, "r"), cancellationToken: Ct);
        var admin = Controller(f, "t", "boss", admin: true);

        var all = Body(await Browse(admin));
        var item = all.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == preference.Id);
        Assert.Equal("preference", item.GetProperty("category").GetString());
        Assert.Equal(["FullText"], item.GetProperty("tiers").EnumerateArray().Select(t => t.GetString()));

        var onlyPreference = Body(await admin.Browse(null, null, null, null, "PREFERENCE", null, null, null, null, 25, 0, Ct));
        Assert.Equal(1, onlyPreference.GetProperty("total").GetInt32());
        Assert.Equal(preference.Id, onlyPreference.GetProperty("items")[0].GetProperty("id").GetString());

        Assert.Equal(4, Body(await admin.Browse(null, null, null, null, null, "fulltext", null, null, null, 25, 0, Ct)).GetProperty("total").GetInt32());
        Assert.Equal(0, Body(await admin.Browse(null, null, null, null, null, "Graph", null, null, null, 25, 0, Ct)).GetProperty("total").GetInt32());
        Assert.IsType<BadRequestObjectResult>(await admin.Browse(null, null, null, null, null, "cloud", null, null, null, 25, 0, Ct));

        // The list of one user's own memories carries them too.
        var own = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(await Controller(f, "t", "u1", admin: false).List(null, Ct)).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains(own.EnumerateArray(), i => i.GetProperty("category").GetString() == "preference");
    }

    [Fact]
    public async Task Browse_DoesNotListDeletedMemories()
    {
        var f = await CreateAsync();
        var admin = Controller(f, "t", "boss", admin: true);
        await f.Service.DeleteAsync("t", "u1", f.Ids["a"], Ct);

        Assert.Equal(2, Body(await Browse(admin)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task EraseOne_AdministratorDeletesAnyMemoryOfTheTenant_NotAnotherTenants()
    {
        var f = await CreateAsync();
        var admin = Controller(f, "t", "boss", admin: true);

        Assert.IsType<OkObjectResult>(await admin.EraseOne(f.Ids["c"], Ct));
        Assert.IsType<NotFoundResult>(await admin.EraseOne(f.Ids["c"], Ct));
        Assert.IsType<NotFoundResult>(await admin.EraseOne(f.Ids["x"], Ct));
        Assert.Single(await f.Service.ListByUserAsync("other", "u1", cancellationToken: Ct));
        Assert.Empty(await f.Service.ListByUserAsync("t", "u2", cancellationToken: Ct));
    }

    [Fact]
    public async Task EraseOne_MemberCanOnlyDeleteTheirOwn_AndOthersLookMissing()
    {
        var f = await CreateAsync();
        var member = Controller(f, "t", "u1", admin: false);

        Assert.IsType<NotFoundResult>(await member.EraseOne(f.Ids["c"], Ct));
        Assert.Single(await f.Service.ListByUserAsync("t", "u2", cancellationToken: Ct));
        Assert.IsType<OkObjectResult>(await member.EraseOne(f.Ids["a"], Ct));
    }

    [Fact]
    public async Task EraseMany_DeletesWhatItMay_CountsTheRest_AndBoundsTheBatch()
    {
        var f = await CreateAsync();
        var admin = Controller(f, "t", "boss", admin: true);

        var body = Body(await admin.EraseMany(
            new UserMemoriesController.EraseMemoriesRequest([f.Ids["a"], f.Ids["c"], f.Ids["x"], "missing", f.Ids["a"]]), Ct));

        Assert.Equal(2, body.GetProperty("deleted").GetInt32());
        Assert.Equal(2, body.GetProperty("skipped").GetInt32());
        Assert.Single(await f.Service.ListByUserAsync("t", "u1", cancellationToken: Ct));
        Assert.IsType<BadRequestObjectResult>(await admin.EraseMany(new UserMemoriesController.EraseMemoriesRequest([]), Ct));
        var tooMany = Enumerable.Range(0, UserMemoriesController.MaxBulk + 1).Select(i => $"m{i}").ToArray();
        Assert.IsType<BadRequestObjectResult>(await admin.EraseMany(new UserMemoriesController.EraseMemoriesRequest(tooMany), Ct));
    }
}
