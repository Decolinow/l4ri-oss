using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Lari.AI.Api;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// The user media routes: owner-only (404 for anyone else), the safety headers, <c>Range</c> (206 and 416), expiry (410 before the sweeper),
/// the short access and its token route, early delete, the list that never shows a storage key, and 404 when the store is not registered.
/// </summary>
public sealed class UserMediaEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Bytes = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = Start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class MemoryStorage : IObjectStorage
    {
        private readonly Dictionary<string, StoredObject> _objects = [];
        public string ProviderName => "storage-memory";
        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default) { _objects[obj.Key] = obj; return Task.FromResult(obj.Key); }
        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.GetValueOrDefault(key));
        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.Remove(key));
        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.ContainsKey(key));
        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<string>>(_objects.Keys.ToArray());
    }

    private sealed class Resolver(IObjectStorage storage) : IStorageUsageResolver
    {
        public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
            => Task.FromResult(storage);
    }

    private sealed class World
    {
        public Clock Clock { get; } = new();
        public InMemoryUserMediaRecordStore Records { get; } = new();
        public HmacUserMediaTokenProtector Tokens { get; } = new(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef"));
        public ObjectStorageUserMediaStore Store { get; }

        public World()
        {
            Store = new ObjectStorageUserMediaStore(new Resolver(new MemoryStorage()), Records, new UserMediaOptions(), Tokens, Clock);
        }

        public Task<UserMediaRecord> PutAsync(string tenant = "tenant-a", string owner = "alice", string contentType = "video/mp4")
            => Store.PutAsync(tenant, owner, new UserMediaPutRequest(contentType, Bytes.Length, "test"), new MemoryStream(Bytes), Ct);

        public UserMediaController Controller(string tenant = "tenant-a", string owner = "alice", bool configured = true)
        {
            var controller = new UserMediaController(configured ? Store : null, new UserMediaOptions());
            controller.ControllerContext = new ControllerContext { HttpContext = Context(tenant, owner) };
            return controller;
        }

        public UserMediaSharedController Shared(bool configured = true)
        {
            var controller = new UserMediaSharedController(configured ? Store : null, Tokens, Clock);
            controller.ControllerContext = new ControllerContext { HttpContext = Context(null, null) };
            return controller;
        }
    }

    private static HttpContext Context(string? tenant, string? owner)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers();
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        if (tenant is not null)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(LariClaimTypes.TenantId, tenant), new Claim(ClaimTypes.NameIdentifier, owner!)], "test"));
        }

        return context;
    }

    private static async Task<(int Status, HttpResponse Response, byte[] Body)> RunAsync(ControllerBase controller, IActionResult result)
    {
        var http = controller.HttpContext;
        http.Response.Headers.Clear();
        http.Response.ContentType = null;
        http.Response.ContentLength = null;
        http.Response.StatusCode = 200;
        http.Response.Body = new MemoryStream();
        await result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        var body = ((MemoryStream)http.Response.Body).ToArray();
        return (http.Response.StatusCode, http.Response, body);
    }

    private static JsonElement Json(byte[] body) => JsonDocument.Parse(body).RootElement;

    [Fact]
    public async Task AnAdministratorListsAndDeletesTheMediaOfAUser_AndBothAreAudited()
    {
        var world = new World();
        var record = await world.PutAsync(owner: "alice");
        var audit = new Lari.AI.Runtime.Identity.Infrastructure.InMemory.InMemorySecurityAuditStore();
        var controller = new UserMediaAdminController(world.Store, audit)
        {
            ControllerContext = new ControllerContext { HttpContext = Context("tenant-a", "boss") }
        };

        var (status, _, body) = await RunAsync(controller, await controller.List("alice", Ct));
        var (deleted, _, _) = await RunAsync(controller, await controller.Delete(record.MediaId, "alice", Ct));
        var (again, _, _) = await RunAsync(controller, await controller.Delete(record.MediaId, "alice", Ct));

        Assert.Equal((200, 204, 404), (status, deleted, again));
        Assert.Equal(record.MediaId, Json(body)[0].GetProperty("mediaId").GetString());
        var trail = await audit.ListAsync("tenant-a", null, 10, Ct);
        Assert.Contains(trail, entry => entry.Action == Lari.AI.Core.Identity.Auditing.SecurityAuditAction.MediaListedByAdmin);
        Assert.Contains(trail, entry => entry.Action == Lari.AI.Core.Identity.Auditing.SecurityAuditAction.MediaDeletedByAdmin);
    }

    [Fact]
    public async Task WithoutAnAuditStore_AnAdministratorDeletesNothing()
    {
        var world = new World();
        var record = await world.PutAsync(owner: "alice");
        var controller = new UserMediaAdminController(world.Store)
        {
            ControllerContext = new ControllerContext { HttpContext = Context("tenant-a", "boss") }
        };

        var (status, _, _) = await RunAsync(controller, await controller.Delete(record.MediaId, "alice", Ct));

        Assert.Equal(409, status);
        Assert.NotNull(await world.Store.GetRecordAsync("tenant-a", "alice", record.MediaId, Ct));
    }

    [Fact]
    public async Task TheOwnerGetsTheBytes_WithHeadersThatKeepThemInert()
    {
        var world = new World();
        var record = await world.PutAsync();
        var controller = world.Controller();

        var (status, response, body) = await RunAsync(controller, await controller.Content(record.MediaId, null, Ct));

        Assert.Equal(200, status);
        Assert.Equal(Bytes, body);
        Assert.Equal("video/mp4", response.ContentType);
        Assert.Equal(100, response.ContentLength);
        Assert.Equal("nosniff", response.Headers["X-Content-Type-Options"]);
        Assert.Equal("private, no-store", response.Headers.CacheControl);
        Assert.Equal("sandbox; default-src 'none'", response.Headers["Content-Security-Policy"]);
        Assert.Equal("bytes", response.Headers.AcceptRanges);
        Assert.Equal($"inline; filename=lari-video-{record.CreatedAt.UtcDateTime:yyyyMMdd-HHmmss}.mp4", response.Headers.ContentDisposition);
        Assert.DoesNotContain(record.MediaId, response.Headers.ContentDisposition.ToString());
    }

    [Fact]
    public async Task AttachmentIsHonored_AndAnUnknownDispositionIs400()
    {
        var world = new World();
        var record = await world.PutAsync(contentType: "image/png");
        var controller = world.Controller();

        var (_, response, _) = await RunAsync(controller, await controller.Content(record.MediaId, "attachment", Ct));
        Assert.StartsWith("attachment;", response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);
        // The file name is made from the creation time, like the inline one; the media id is never part of it.
        Assert.Equal($"attachment; filename=lari-image-{record.CreatedAt.UtcDateTime:yyyyMMdd-HHmmss}.png", response.Headers.ContentDisposition);
        Assert.DoesNotContain(record.MediaId, response.Headers.ContentDisposition.ToString());

        var bad = world.Controller();
        var (status, _, body) = await RunAsync(bad, await bad.Content(record.MediaId, "download", Ct));
        Assert.Equal(400, status);
        Assert.Equal("invalid_disposition", Json(body).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("bytes=10-19", 206, 10, 19)]
    [InlineData("bytes=90-", 206, 90, 99)]
    [InlineData("bytes=-5", 206, 95, 99)]
    [InlineData("bytes=0-999", 200, 0, 99)]
    public async Task ARangeGives206WithContentRange(string header, int expectedStatus, int first, int last)
    {
        var world = new World();
        var record = await world.PutAsync();
        var controller = world.Controller();
        controller.Request.Headers.Range = header;

        var (status, response, body) = await RunAsync(controller, await controller.Content(record.MediaId, null, Ct));

        Assert.Equal(expectedStatus, status);
        Assert.Equal(Bytes[first..(last + 1)], body);
        Assert.Equal(last - first + 1, response.ContentLength);
        if (expectedStatus == 206)
        {
            Assert.Equal($"bytes {first}-{last}/100", response.Headers.ContentRange);
        }
    }

    [Theory]
    [InlineData("bytes=100-")]
    [InlineData("bytes=500-600")]
    public async Task ARangeThatDoesNotFitGives416(string header)
    {
        var world = new World();
        var record = await world.PutAsync();
        var controller = world.Controller();
        controller.Request.Headers.Range = header;

        var (status, response, body) = await RunAsync(controller, await controller.Content(record.MediaId, null, Ct));

        Assert.Equal(416, status);
        Assert.Equal("bytes */100", response.Headers.ContentRange);
        Assert.Empty(body);
    }

    [Theory]
    [InlineData("bytes=0-9,20-29")]
    [InlineData("items=0-9")]
    [InlineData("bytes=abc")]
    public async Task ARangeTheServerWillNotHonorIsIgnored(string header)
    {
        var world = new World();
        var record = await world.PutAsync();
        var controller = world.Controller();
        controller.Request.Headers.Range = header;

        var (status, _, body) = await RunAsync(controller, await controller.Content(record.MediaId, null, Ct));

        Assert.Equal(200, status);
        Assert.Equal(Bytes, body);
    }

    [Fact]
    public async Task SomeoneElsesMedia_IsA404_WithTheSameAnswerAsAnUnknownId_OnEveryRoute()
    {
        var world = new World();
        var record = await world.PutAsync();
        var unknown = new string('0', 32);

        foreach (var (tenant, owner, id) in new[] { ("tenant-a", "bob", record.MediaId), ("tenant-b", "alice", record.MediaId), ("tenant-a", "alice", unknown) })
        {
            var controller = world.Controller(tenant, owner);
            var (contentStatus, _, contentBody) = await RunAsync(controller, await controller.Content(id, null, Ct));
            var (accessStatus, _, accessBody) = await RunAsync(controller, await controller.Access(id, null, Ct));
            var (deleteStatus, _, deleteBody) = await RunAsync(controller, await controller.Delete(id, Ct));

            Assert.Equal([404, 404, 404], [contentStatus, accessStatus, deleteStatus]);
            Assert.All(new[] { contentBody, accessBody, deleteBody }, body => Assert.Equal("user_media_not_found", Json(body).GetProperty("code").GetString()));
        }

        var owner0 = world.Controller();
        Assert.Equal(200, (await RunAsync(owner0, await owner0.Content(record.MediaId, null, Ct))).Status);
    }

    [Fact]
    public async Task AnExpiredItem_Is410_BeforeTheSweeperRuns_ForReadAndAccess()
    {
        var world = new World();
        var record = await world.PutAsync();
        world.Clock.Advance(TimeSpan.FromDays(7));
        var controller = world.Controller();

        var (contentStatus, _, contentBody) = await RunAsync(controller, await controller.Content(record.MediaId, null, Ct));
        var (accessStatus, _, accessBody) = await RunAsync(controller, await controller.Access(record.MediaId, null, Ct));

        Assert.Equal([410, 410], [contentStatus, accessStatus]);
        Assert.Equal("user_media_expired", Json(contentBody).GetProperty("code").GetString());
        Assert.Equal("user_media_expired", Json(accessBody).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Delete_IsOwnerOnly_Returns204_AndTheMediaIsGoneAfterwards()
    {
        var world = new World();
        var record = await world.PutAsync();
        var stranger = world.Controller(owner: "bob");
        Assert.Equal(404, (await RunAsync(stranger, await stranger.Delete(record.MediaId, Ct))).Status);

        var controller = world.Controller();
        Assert.Equal(204, (await RunAsync(controller, await controller.Delete(record.MediaId, Ct))).Status);
        var (status, _, body) = await RunAsync(controller, await controller.Content(record.MediaId, null, Ct));
        Assert.Equal(410, status);
        Assert.Equal("user_media_deleted", Json(body).GetProperty("code").GetString());
        Assert.Equal(404, (await RunAsync(controller, await controller.Delete(record.MediaId, Ct))).Status);
    }

    [Fact]
    public async Task List_ShowsOnlyTheCallersMetadata_AndNeverAStorageKey()
    {
        var world = new World();
        var mine = await world.PutAsync();
        await world.PutAsync(owner: "bob");
        var controller = world.Controller();

        var (status, _, body) = await RunAsync(controller, await controller.List(Ct));

        Assert.Equal(200, status);
        var item = Assert.Single(Json(body).EnumerateArray());
        Assert.Equal(mine.MediaId, item.GetProperty("mediaId").GetString());
        Assert.Equal("available", item.GetProperty("state").GetString());
        Assert.False(item.TryGetProperty("storageKey", out _));
        Assert.DoesNotContain("user-media/", Encoding.UTF8.GetString(body), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Access_GivesAHostTokenUrl_ThatTheSharedRouteServes_WithRange()
    {
        var world = new World();
        var record = await world.PutAsync();
        var controller = world.Controller();

        var (status, _, body) = await RunAsync(controller, await controller.Access(record.MediaId, new UserMediaController.AccessRequest("attachment", 120), Ct));

        Assert.Equal(200, status);
        var json = Json(body);
        Assert.Equal("host-token", json.GetProperty("mode").GetString());
        Assert.Equal("attachment", json.GetProperty("disposition").GetString());
        Assert.Equal(Start.AddSeconds(120), json.GetProperty("expiresAt").GetDateTimeOffset());
        var url = json.GetProperty("url").GetString()!;
        Assert.StartsWith($"/api/lari/media/{record.MediaId}/shared?token=", url, StringComparison.Ordinal);
        var token = Uri.UnescapeDataString(url[(url.IndexOf("token=", StringComparison.Ordinal) + 6)..]);

        var shared = world.Shared();
        shared.Request.Headers.Range = "bytes=10-19";
        var (sharedStatus, response, sharedBody) = await RunAsync(shared, await shared.Shared(record.MediaId, token, Ct));
        Assert.Equal(206, sharedStatus);
        Assert.Equal(Bytes[10..20], sharedBody);
        Assert.Equal("nosniff", response.Headers["X-Content-Type-Options"]);
        Assert.StartsWith("attachment;", response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);

        var again = world.Shared();
        Assert.Equal(200, (await RunAsync(again, await again.Shared(record.MediaId, token, Ct))).Status);
    }

    [Fact]
    public async Task TheSharedRoute_AnswersTheSame404_ForEveryBadToken()
    {
        var world = new World();
        var record = await world.PutAsync();
        var other = await world.PutAsync();
        var grant = (await world.Store.CreateAccessAsync("tenant-a", "alice", record.MediaId, UserMediaDisposition.Inline, TimeSpan.FromMinutes(5), Ct))!;
        var expiredGrant = (await world.Store.CreateAccessAsync("tenant-a", "alice", record.MediaId, UserMediaDisposition.Inline, TimeSpan.FromSeconds(10), Ct))!;
        world.Clock.Advance(TimeSpan.FromSeconds(11));

        var attempts = new (string MediaId, string? Token)[]
        {
            (record.MediaId, null),
            (record.MediaId, ""),
            (record.MediaId, "garbage"),
            (record.MediaId, grant.Token + "x"),
            (other.MediaId, grant.Token),
            (record.MediaId, expiredGrant.Token),
        };
        foreach (var (mediaId, token) in attempts)
        {
            var shared = world.Shared();
            var (status, _, body) = await RunAsync(shared, await shared.Shared(mediaId, token, Ct));
            Assert.Equal(404, status);
            Assert.Equal("user_media_not_found", Json(body).GetProperty("code").GetString());
        }

        var good = world.Shared();
        Assert.Equal(200, (await RunAsync(good, await good.Shared(record.MediaId, grant.Token, Ct))).Status);
    }

    [Fact]
    public async Task ATokenStopsWorking_WhenTheMediaIsDeleted()
    {
        var world = new World();
        var record = await world.PutAsync();
        var grant = (await world.Store.CreateAccessAsync("tenant-a", "alice", record.MediaId, UserMediaDisposition.Inline, TimeSpan.FromMinutes(5), Ct))!;
        await world.Store.DeleteAsync("tenant-a", "alice", record.MediaId, Ct);

        var shared = world.Shared();
        var (status, _, body) = await RunAsync(shared, await shared.Shared(record.MediaId, grant.Token, Ct));

        Assert.Equal(410, status);
        Assert.Equal("user_media_deleted", Json(body).GetProperty("code").GetString());
    }

    [Fact]
    public async Task WithoutAStore_EveryRouteIs404_NotConfigured()
    {
        var world = new World();
        var controller = world.Controller(configured: false);
        var results = new[]
        {
            await RunAsync(controller, await controller.List(Ct)),
            await RunAsync(controller, await controller.Content("x", null, Ct)),
            await RunAsync(controller, await controller.Access("x", null, Ct)),
            await RunAsync(controller, await controller.Delete("x", Ct)),
        };

        Assert.All(results, result =>
        {
            Assert.Equal(404, result.Status);
            Assert.Equal("user_media_not_configured", Json(result.Body).GetProperty("code").GetString());
        });
        var shared = world.Shared(configured: false);
        Assert.Equal(404, (await RunAsync(shared, await shared.Shared("x", "t", Ct))).Status);
    }

    [Fact]
    public async Task ACallerWithoutAUserId_Is401()
    {
        var world = new World();
        var controller = world.Controller(owner: "");

        Assert.IsType<UnauthorizedResult>(await controller.List(Ct));
        Assert.IsType<UnauthorizedResult>(await controller.Content("x", null, Ct));
    }

    [Fact]
    public void TheRoutes_AreAuthenticatedAndTenantScoped_ExceptTheTokenRoute()
    {
        var type = typeof(UserMediaController);
        Assert.NotNull(type.GetCustomAttribute<AuthorizeAttribute>());
        Assert.NotNull(type.GetCustomAttribute<RequireTenantClaimAttribute>());
        Assert.Equal("api/lari/media", type.GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.Equal("{mediaId}/content", type.GetMethod(nameof(UserMediaController.Content), BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!.GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Equal("{mediaId}/access", type.GetMethod(nameof(UserMediaController.Access))!.GetCustomAttribute<HttpPostAttribute>()!.Template);
        Assert.Equal("{mediaId}", type.GetMethod(nameof(UserMediaController.Delete))!.GetCustomAttribute<HttpDeleteAttribute>()!.Template);
        Assert.Null(type.GetMethod(nameof(UserMediaController.List))!.GetCustomAttribute<HttpGetAttribute>()!.Template);

        var shared = typeof(UserMediaSharedController);
        Assert.NotNull(shared.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Null(shared.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Equal("{mediaId}/shared", shared.GetMethod(nameof(UserMediaSharedController.Shared))!.GetCustomAttribute<HttpGetAttribute>()!.Template);
    }

    [Fact]
    public async Task TheQuotaException_Is413_WithTheLimit()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var handler = new UserMediaQuotaExceededExceptionHandler();

        Assert.False(await handler.TryHandleAsync(context, new InvalidOperationException(), Ct));
        var handled = await handler.TryHandleAsync(context, new UserMediaQuotaExceededException("Too many.", "items", 50, 50), Ct);

        Assert.True(handled);
        Assert.Equal(413, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        var json = (await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: Ct)).RootElement;
        Assert.Equal("user_media_quota_exceeded", json.GetProperty("code").GetString());
        Assert.Equal("items", json.GetProperty("limit").GetString());
        Assert.Equal(50, json.GetProperty("max").GetInt64());
    }

    [Fact]
    public void TheWebRegistration_AddsTheQuotaHandler_AndTheDataProtectionTokenProtector()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariWebApi();
        services.AddLariWeb();
        using var provider = services.BuildServiceProvider();

        Assert.Contains(provider.GetServices<IExceptionHandler>(), handler => handler is UserMediaQuotaExceededExceptionHandler);
        var protector = provider.GetRequiredService<IUserMediaTokenProtector>();
        Assert.IsType<DataProtectionUserMediaTokenProtector>(protector);
        var payload = new UserMediaTokenPayload("t", "u", "m", UserMediaDisposition.Attachment, Start);
        Assert.Equal(payload, protector.Unprotect(protector.Protect(payload)));
        Assert.Null(protector.Unprotect("not-a-token"));
        Assert.Null(protector.Unprotect(""));
    }

    [Fact]
    public void ATokenFromAnotherKeyRing_DoesNotOpen()
    {
        var one = new DataProtectionUserMediaTokenProtector(new EphemeralDataProtectionProvider());
        var two = new DataProtectionUserMediaTokenProtector(new EphemeralDataProtectionProvider());
        var token = one.Protect(new UserMediaTokenPayload("t", "u", "m", UserMediaDisposition.Inline, Start));

        Assert.NotNull(one.Unprotect(token));
        Assert.Null(two.Unprotect(token));
    }
}
