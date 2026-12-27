using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The per-user media store through the real host: <c>Program.cs</c> registers it, the routes need a signed-in caller, only the owner
/// reads, a caller of another tenant gets 404, <c>Range</c> works over HTTP, the short access opens the token route without a bearer
/// header, an invalid <c>Lari:UserMedia:*</c> value stops the host at start, and the host keeps booting with the store registered.
/// Bytes are stored through the store (the upload route is a later step) on the local disk provider in a temporary folder.
/// </summary>
public sealed class CoreApiUserMediaJourneyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"l4ri-user-media-{Guid.NewGuid():N}");

    private static readonly byte[] Bytes = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private CoreApiFactory Host(params (string Key, string Value)[] settings)
        => new()
        {
            Settings = new Dictionary<string, string?>(
                settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))
                    .Append(new("Modules:storage:local:RootPath", _root)))
        };

    private static async Task<string> UserIdAsync(HttpClient client)
    {
        using var me = JsonDocument.Parse(await client.GetStringAsync("/api/auth/me", TestContext.Current.CancellationToken));
        return me.RootElement.EnumerateObject().First(p => p.Name.Equals("userId", StringComparison.OrdinalIgnoreCase)).Value.GetString()!;
    }

    [Fact]
    public async Task TheOwnerReadsTheMediaWithRange_AndEveryoneElseGets404()
    {
        await using var factory = Host();
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        await using var otherTenant = await CoreApiTestTenant.CreateAdditionalAsync(factory, owner);
        var ct = TestContext.Current.CancellationToken;
        var store = factory.Services.GetRequiredService<IUserMediaStore>();
        var record = await store.PutAsync(
            owner.TenantId, await UserIdAsync(owner.Client),
            new UserMediaPutRequest("video/mp4", Bytes.Length, "journey-test"), new MemoryStream(Bytes), ct);

        using var whole = await owner.Client.GetAsync($"/api/lari/media/{record.MediaId}/content", ct);
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal(Bytes, await whole.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal("nosniff", whole.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("no-store", whole.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.Equal("video/mp4", whole.Content.Headers.ContentType!.MediaType);

        using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/lari/media/{record.MediaId}/content");
        rangeRequest.Headers.Range = new RangeHeaderValue(50, 59);
        using var part = await owner.Client.SendAsync(rangeRequest, ct);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(Bytes[50..60], await part.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal(new ContentRangeHeaderValue(50, 59, 200), part.Content.Headers.ContentRange);

        using var list = JsonDocument.Parse(await owner.Client.GetStringAsync("/api/lari/media", ct));
        Assert.Equal(record.MediaId, Assert.Single(list.RootElement.EnumerateArray()).GetProperty("mediaId").GetString());

        using var foreign = await otherTenant.Client.GetAsync($"/api/lari/media/{record.MediaId}/content", ct);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var foreignAccess = await otherTenant.Client.PostAsync($"/api/lari/media/{record.MediaId}/access", null, ct);
        Assert.Equal(HttpStatusCode.NotFound, foreignAccess.StatusCode);
        using var foreignDelete = await otherTenant.Client.DeleteAsync($"/api/lari/media/{record.MediaId}", ct);
        Assert.Equal(HttpStatusCode.NotFound, foreignDelete.StatusCode);
        using var foreignList = JsonDocument.Parse(await otherTenant.Client.GetStringAsync("/api/lari/media", ct));
        Assert.Empty(foreignList.RootElement.EnumerateArray());

        using var anonymous = factory.CreateClient();
        using var noToken = await anonymous.GetAsync($"/api/lari/media/{record.MediaId}/content", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
    }

    [Fact]
    public async Task TheShortAccess_OpensTheTokenRouteWithoutABearerHeader_UntilTheMediaIsDeleted()
    {
        await using var factory = Host();
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var store = factory.Services.GetRequiredService<IUserMediaStore>();
        var record = await store.PutAsync(
            owner.TenantId, await UserIdAsync(owner.Client),
            new UserMediaPutRequest("image/png", Bytes.Length, "journey-test"), new MemoryStream(Bytes), ct);

        using var access = await owner.Client.PostAsync($"/api/lari/media/{record.MediaId}/access", null, ct);
        Assert.Equal(HttpStatusCode.OK, access.StatusCode);
        using var grant = JsonDocument.Parse(await access.Content.ReadAsStringAsync(ct));
        Assert.Equal("host-token", grant.RootElement.GetProperty("mode").GetString());
        var url = grant.RootElement.GetProperty("url").GetString()!;

        using var anonymous = factory.CreateClient();
        using var viaToken = await anonymous.GetAsync(url, ct);
        Assert.Equal(HttpStatusCode.OK, viaToken.StatusCode);
        Assert.Equal(Bytes, await viaToken.Content.ReadAsByteArrayAsync(ct));
        using var tampered = await anonymous.GetAsync(url + "x", ct);
        Assert.Equal(HttpStatusCode.NotFound, tampered.StatusCode);

        using var deleted = await owner.Client.DeleteAsync($"/api/lari/media/{record.MediaId}", ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var afterDelete = await anonymous.GetAsync(url, ct);
        Assert.Equal(HttpStatusCode.Gone, afterDelete.StatusCode);
        using var ownerAfter = await owner.Client.GetAsync($"/api/lari/media/{record.MediaId}/content", ct);
        Assert.Equal(HttpStatusCode.Gone, ownerAfter.StatusCode);
    }

    [Fact]
    public async Task TheQuota_IsEnforcedByTheStoreTheHostRegisters()
    {
        await using var factory = Host(("Lari:UserMedia:MaxItemsPerUser", "1"));
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var store = factory.Services.GetRequiredService<IUserMediaStore>();
        var userId = await UserIdAsync(owner.Client);
        await store.PutAsync(owner.TenantId, userId, new UserMediaPutRequest("image/png", 4, "t"), new MemoryStream([1, 2, 3, 4]), ct);

        var error = await Assert.ThrowsAsync<UserMediaQuotaExceededException>(() => store.PutAsync(
            owner.TenantId, userId, new UserMediaPutRequest("image/png", 4, "t"), new MemoryStream([1, 2, 3, 4]), ct));

        Assert.Equal("items", error.Limit);
    }

    [Fact]
    public void TheHost_RegistersTheStoreAndTheSweeper()
    {
        using var factory = Host(("Lari:UserMedia:RetentionDays", "3"));
        using var client = factory.CreateClient();

        Assert.IsType<ObjectStorageUserMediaStore>(factory.Services.GetRequiredService<IUserMediaStore>());
        Assert.Single(factory.Services.GetServices<IHostedService>().OfType<UserMediaExpiryService>());
        Assert.Equal(3, factory.Services.GetRequiredService<Lari.AI.Storage.Configuration.UserMediaOptions>().RetentionDays);
    }

    [Fact]
    public void TheHost_StopsAtStartup_OnAnInvalidUserMediaSetting()
    {
        using var factory = Host(("Lari:UserMedia:RetentionDays", "99"));

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Lari:UserMedia:RetentionDays", error.ToString(), StringComparison.Ordinal);
    }
}
