using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

/// <summary>Who read or erased the memories of another user is recorded, and the administrator browse pages past the first thousand.</summary>
public sealed class UserMemoriesAuditAndPagingTests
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

    private sealed record Fixture(CompositeMemoryService Service, InMemoryMemoryAuditStore Audit, InMemorySecurityAuditStore Security);

    private static Fixture Create()
    {
        var audit = new InMemoryMemoryAuditStore();
        return new Fixture(new CompositeMemoryService([new NoopBackend()], auditStore: audit), audit, new InMemorySecurityAuditStore());
    }

    private static UserMemoriesController Controller(Fixture f, string user, bool admin)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, "t") };
        if (admin) claims.AddRange(TestAccess.Administrator());
        return new UserMemoriesController(f.Service, f.Audit, f.Security)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
    }

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static async Task<string> SaveAsync(Fixture f, string user, string text)
        => (await f.Service.SaveAsync("t", user, new SaveMemoryCommand(text, "s", "run", "general", 3, "r"), cancellationToken: Ct)).Id;

    private static async Task<IReadOnlyList<SecurityAuditEntry>> AuditedAsync(Fixture f)
        => await f.Security.ListAsync("t", null, 100, Ct);

    [Fact]
    public async Task ListingTheMemoriesOfAnotherUser_IsAudited_ButYourOwnIsNot()
    {
        var f = Create();
        await SaveAsync(f, "u1", "likes tea");

        await Controller(f, "u1", admin: false).List(null, Ct);
        Assert.Empty(await AuditedAsync(f));

        await Controller(f, "boss", admin: true).List("u1", Ct);
        var entry = Assert.Single(await AuditedAsync(f));
        Assert.Equal(SecurityAuditAction.MemoriesListedByOther, entry.Action);
        Assert.Equal("u1", entry.Identifier);
        Assert.Equal("boss", entry.UserId);
    }

    [Fact]
    public async Task ErasingAllTheMemoriesOfAnotherUser_IsAudited_WithTheCount()
    {
        var f = Create();
        await SaveAsync(f, "u1", "likes tea");
        await SaveAsync(f, "u1", "lives in Lisbon");

        await Controller(f, "u1", admin: false).EraseAll(null, Ct);
        Assert.Empty(await AuditedAsync(f));

        await SaveAsync(f, "u1", "likes coffee");
        Assert.IsType<OkObjectResult>(await Controller(f, "boss", admin: true).EraseAll("u1", Ct));
        // One entry before the delete (it started) and one after it, with the count.
        var entries = (await AuditedAsync(f)).OrderBy(entry => entry.Timestamp).ToArray();
        Assert.Equal(2, entries.Length);
        Assert.All(entries, entry =>
        {
            Assert.Equal(SecurityAuditAction.MemoriesErasedByOther, entry.Action);
            Assert.Equal("u1", entry.Identifier);
        });
        Assert.Contains(entries, entry => entry.Detail.Contains("\"phase\":\"started\"") );
        Assert.Contains(entries, entry => entry.Detail.Contains("\"phase\":\"completed\"") && entry.Detail.Contains("\"deleted\":1"));
    }

    [Fact]
    public async Task TheErasureOfAnotherUser_IsRecordedBeforeAnythingIsDeleted()
    {
        var f = Create();
        await SaveAsync(f, "u1", "likes tea");
        var failing = new UserMemoriesController(f.Service, f.Audit, new FailingAuditStore())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        new List<Claim> { new(ClaimTypes.NameIdentifier, "boss"), new(LariClaimTypes.TenantId, "t") }.Concat(TestAccess.Administrator()), "test"))
                }
            }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.EraseAll("u1", Ct));

        Assert.Single(await f.Service.ListByUserAsync("t", "u1", cancellationToken: Ct));
    }

    private sealed class FailingAuditStore : ISecurityAuditStore
    {
        public ValueTask RecordAsync(SecurityAuditEntry entry, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The audit store is down.");

        public ValueTask<IReadOnlyList<SecurityAuditEntry>> ListAsync(string tenantId, string? userId, int limit, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<SecurityAuditEntry>>([]);
    }

    [Fact]
    public async Task ErasingOneMemoryOfAnotherUser_IsAudited_ButYourOwnIsNot()
    {
        var f = Create();
        var own = await SaveAsync(f, "boss", "my own");
        var theirs = await SaveAsync(f, "u1", "their memory");
        var boss = Controller(f, "boss", admin: true);

        Assert.IsType<OkObjectResult>(await boss.EraseOne(own, Ct));
        Assert.Empty(await AuditedAsync(f));

        Assert.IsType<OkObjectResult>(await boss.EraseOne(theirs, Ct));
        var entry = Assert.Single(await AuditedAsync(f));
        Assert.Equal(SecurityAuditAction.MemoriesErasedByOther, entry.Action);
        Assert.Equal("u1", entry.Identifier);
        Assert.Contains(theirs, entry.Detail);
        // The text of the memory is never put in the audit.
        Assert.DoesNotContain("their memory", entry.Detail);
    }

    [Fact]
    public async Task ErasingSeveralMemories_IsAuditedOncePerOwner()
    {
        var f = Create();
        var a = await SaveAsync(f, "u1", "one");
        var b = await SaveAsync(f, "u1", "two");
        var c = await SaveAsync(f, "u2", "three");

        await Controller(f, "boss", admin: true).EraseMany(new UserMemoriesController.EraseMemoriesRequest([a, b, c]), Ct);

        var entries = await AuditedAsync(f);
        Assert.Equal(2, entries.Count);
        Assert.Equal(["u1", "u2"], entries.Select(e => e.Identifier).Order());
    }

    [Fact]
    public async Task Browse_IsAudited_WithoutTheSearchedText()
    {
        var f = Create();
        await SaveAsync(f, "u1", "likes tea");

        await Controller(f, "boss", admin: true).Browse(null, null, null, null, null, null, "tea", null, null, 25, 0, Ct);
        await Controller(f, "boss", admin: true).Browse("u1", null, null, null, null, null, null, null, null, 25, 0, Ct);

        var entries = (await AuditedAsync(f)).OrderBy(entry => entry.Timestamp).ToArray();
        Assert.Equal(2, entries.Length);
        Assert.All(entries, entry =>
        {
            Assert.Equal(SecurityAuditAction.MemoriesBrowsed, entry.Action);
            Assert.Equal("boss", entry.UserId);
            Assert.DoesNotContain("tea", entry.Detail);
        });
        Assert.Equal(["*", "u1"], entries.Select(entry => entry.Identifier).Order(StringComparer.Ordinal));
        Assert.Contains(entries, entry => entry.Detail.Contains("\"text\""));
    }

    [Fact]
    public async Task Browse_OfYourOwnMemories_IsNotAudited()
    {
        var f = Create();
        await SaveAsync(f, "boss", "my own");

        await Controller(f, "boss", admin: true).Browse("boss", null, null, null, null, null, null, null, null, 25, 0, Ct);

        Assert.Empty(await AuditedAsync(f));
    }

    [Fact]
    public async Task Browse_PagesPastTheNewestThousandMemories()
    {
        var f = Create();
        for (var i = 0; i < 1_150; i++)
        {
            await SaveAsync(f, "u1", $"memory {i}");
        }

        var body = Body(await Controller(f, "boss", admin: true).Browse(null, null, null, null, null, null, null, null, null, 100, 1_100, Ct));

        Assert.Equal(1_150, body.GetProperty("total").GetInt32());
        Assert.Equal(50, body.GetProperty("items").GetArrayLength());
        Assert.False(body.GetProperty("truncated").GetBoolean());
    }
}
