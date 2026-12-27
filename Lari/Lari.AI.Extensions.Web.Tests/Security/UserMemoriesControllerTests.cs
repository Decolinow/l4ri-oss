using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using System.Reflection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class UserMemoriesControllerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static UserMemoriesController Controller(IMemoryService? service, string tenant, string user, bool admin = false, bool withAuditStore = true)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, tenant) };
        if (admin) claims.AddRange(TestAccess.Administrator());
        return new UserMemoriesController(service, null, withAuditStore ? new InMemorySecurityAuditStore() : null)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
    }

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

    private static async Task<IMemoryService> ServiceWithMemoriesAsync()
    {
        var service = new CompositeMemoryService([new NoopBackend()], auditStore: new InMemoryMemoryAuditStore());
        foreach (var (tenant, user) in new[] { ("t", "u1"), ("t", "u1"), ("t", "u2"), ("other", "u1") })
        {
            await service.SaveAsync(tenant, user, new SaveMemoryCommand("fact", "s", "r", "general", 3, "because"), cancellationToken: Ct);
        }

        return service;
    }

    [Fact]
    public void ControllerRequiresAnAuthenticatedUser() =>
        Assert.NotNull(typeof(UserMemoriesController).GetCustomAttribute<AuthorizeAttribute>());

    [Fact]
    public async Task AUserListsAndErasesTheirOwnMemories()
    {
        var service = await ServiceWithMemoriesAsync();
        var member = Controller(service, "t", "u1");

        var listed = Assert.IsType<OkObjectResult>(await member.List(null, Ct));
        Assert.Equal(2, ((System.Collections.IEnumerable)listed.Value!).Cast<object>().Count());

        var erased = Assert.IsType<OkObjectResult>(await member.EraseAll(null, Ct));
        Assert.Equal(2, (int)erased.Value!.GetType().GetProperty("deleted")!.GetValue(erased.Value)!);
        Assert.Empty(await service.ListByUserAsync("t", "u1", cancellationToken: Ct));
        Assert.Single(await service.ListByUserAsync("t", "u2", cancellationToken: Ct));
    }

    [Fact]
    public async Task ErasingAUser_RedactsTheirSearchExcerpts_AndLeavesAnotherTenantsEntriesWithTheSameUserIdIntact()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new NoopBackend()], auditStore: audit);
        await service.SearchAsync("t", "u1", "where is my passport", cancellationToken: Ct);
        await service.SearchAsync("other", "u1", "where is my passport", cancellationToken: Ct);
        var admin = Controller(service, "t", "boss", admin: true);

        Assert.IsType<OkObjectResult>(await admin.EraseAll("u1", Ct));

        var erased = (await audit.ListAsync("t", "u1", 10, Ct)).Where(entry => entry.Action == MemoryAuditAction.Search).ToArray();
        Assert.NotEmpty(erased);
        Assert.All(erased, entry => Assert.Equal(MemoryAuditEntry.RedactedSearchDetail, entry.Detail));
        var untouched = (await audit.ListAsync("other", "u1", 10, Ct)).Where(entry => entry.Action == MemoryAuditAction.Search).ToArray();
        Assert.NotEmpty(untouched);
        Assert.All(untouched, entry => Assert.NotEqual(MemoryAuditEntry.RedactedSearchDetail, entry.Detail));
    }

    [Fact]
    public async Task AnAdministratorListsAndErasesTheMemoriesOfAnyUserOfTheTenant()
    {
        var service = await ServiceWithMemoriesAsync();
        var admin = Controller(service, "t", "boss", admin: true);

        var listed = Assert.IsType<OkObjectResult>(await admin.List("u2", Ct));
        Assert.Single(((System.Collections.IEnumerable)listed.Value!).Cast<object>());

        Assert.IsType<OkObjectResult>(await admin.EraseAll("u2", Ct));
        Assert.Empty(await service.ListByUserAsync("t", "u2", cancellationToken: Ct));
        Assert.Equal(2, (await service.ListByUserAsync("t", "u1", cancellationToken: Ct)).Count);
        Assert.Single(await service.ListByUserAsync("other", "u1", cancellationToken: Ct));
    }

    [Fact]
    public async Task ANonAdministratorAskingForAnotherUsersMemoriesGetsForbidden()
    {
        var service = await ServiceWithMemoriesAsync();
        var member = Controller(service, "t", "u1");

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(await member.List("u2", Ct)).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(await member.EraseAll("u2", Ct)).StatusCode);
        Assert.Single(await service.ListByUserAsync("t", "u2", cancellationToken: Ct));
    }

    [Fact]
    public async Task ErasingTheMemoriesOfAnotherUser_WithoutASecurityAuditStore_IsRefusedAndNothingIsDeleted()
    {
        var service = await ServiceWithMemoriesAsync();
        var admin = Controller(service, "t", "boss", admin: true, withAuditStore: false);

        Assert.IsType<ConflictObjectResult>(await admin.EraseAll("u1", Ct));

        Assert.Equal(2, (await service.ListByUserAsync("t", "u1", cancellationToken: Ct)).Count);
    }

    [Fact]
    public async Task ErasingYourOwnMemories_WithoutASecurityAuditStore_StillWorks()
    {
        var service = await ServiceWithMemoriesAsync();
        var member = Controller(service, "t", "u1", withAuditStore: false);

        Assert.IsType<OkObjectResult>(await member.EraseAll(null, Ct));

        Assert.Empty(await service.ListByUserAsync("t", "u1", cancellationToken: Ct));
    }

    [Fact]
    public async Task AnAdministratorOfAnotherTenantCannotReachTheTenantsMemories()
    {
        var service = await ServiceWithMemoriesAsync();
        var foreignAdmin = Controller(service, "elsewhere", "boss", admin: true);

        var listed = Assert.IsType<OkObjectResult>(await foreignAdmin.List("u1", Ct));
        Assert.Empty(((System.Collections.IEnumerable)listed.Value!).Cast<object>());
        Assert.Equal(2, (await service.ListByUserAsync("t", "u1", cancellationToken: Ct)).Count);
    }

    [Fact]
    public async Task WithoutAMemoryServiceTheRoutesAreNotFound()
    {
        var member = Controller(null, "t", "u1");

        Assert.IsType<NotFoundResult>(await member.List(null, Ct));
        Assert.IsType<NotFoundResult>(await member.EraseAll(null, Ct));
    }
}
