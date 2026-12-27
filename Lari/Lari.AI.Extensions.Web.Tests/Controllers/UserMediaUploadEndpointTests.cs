using System.Reflection;
using System.Security.Claims;
using System.Text;
using Lari.AI.Api;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Extensions.Web;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Images;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// <c>POST api/lari/media/uploads</c> at the controller: what each refusal answers, that the image goes into the store as the caller's
/// only, that the quota exception reaches the host's handler (413), and that the route has its own rate-limit policy registered.
/// The pixel work is the sanitizer's (see the Imaging.Magick tests and the host journey).
/// </summary>
public sealed class UserMediaUploadEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default) => Task.FromResult(storage);
    }

    /// <summary>Returns the input unchanged but for the type and the size read from its header, like the real one without the library.</summary>
    private sealed class PassThroughSanitizer : IUserImageSanitizer
    {
        public Task<SanitizedImage> SanitizeAsync(ReadOnlyMemory<byte> source, UserImageFormat format, CancellationToken cancellationToken = default)
        {
            var info = UserImageInspector.Inspect(source.Span);
            return Task.FromResult(new SanitizedImage(source.ToArray(), info.ContentType, info.Width, info.Height));
        }
    }

    private static (UserMediaController Controller, ObjectStorageUserMediaStore Store) Create(
        UserMediaOptions? options = null, bool store = true, bool sanitizer = true, string tenant = "tenant-a", string owner = "alice", string? contentType = "multipart/form-data; boundary=x", IFormFileCollection? files = null)
    {
        options ??= new UserMediaOptions();
        var media = new ObjectStorageUserMediaStore(
            new Resolver(new MemoryStorage()), new InMemoryUserMediaRecordStore(), options,
            new HmacUserMediaTokenProtector(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef")), TimeProvider.System);
        var controller = new UserMediaController(store ? media : null, options, sanitizer ? new PassThroughSanitizer() : null);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(LariClaimTypes.TenantId, tenant), new Claim(ClaimTypes.NameIdentifier, owner)], "test")),
        };
        if (contentType is not null)
        {
            context.Request.ContentType = contentType;
            context.Request.Form = new FormCollection(new Dictionary<string, StringValues>(), files ?? new FormFileCollection());
        }

        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return (controller, media);
    }

    private static IFormFileCollection Files(params byte[][] contents)
    {
        var files = new FormFileCollection();
        foreach (var content in contents)
        {
            files.Add(new FormFile(new MemoryStream(content), 0, content.Length, "file", "whatever.png")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/png",
            });
        }

        return files;
    }

    private static int Status(IActionResult result) => Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode!.Value;

    private static string Code(IActionResult result)
    {
        var value = Assert.IsAssignableFrom<ObjectResult>(result).Value!;
        return (string)value.GetType().GetProperty("code")!.GetValue(value)!;
    }

    private static byte[] Png(int width = 400, int height = 300)
    {
        var header = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var bytes = new List<byte>(header);
        void Chunk(string type, byte[] body)
        {
            bytes.AddRange(new[] { (byte)(body.Length >> 24), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length });
            bytes.AddRange(Encoding.ASCII.GetBytes(type));
            bytes.AddRange(body);
            bytes.AddRange(new byte[4]);
        }

        Chunk("IHDR", [(byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width, (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height, 8, 2, 0, 0, 0]);
        Chunk("IDAT", [1, 2, 3]);
        Chunk("IEND", []);
        return bytes.ToArray();
    }

    [Fact]
    public async Task AnImageIsStoredForTheCallerWithItsMeasuredSize()
    {
        var (controller, store) = Create(files: Files(Png(640, 480)));

        var result = await controller.Upload(Ct);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = System.Text.Json.JsonSerializer.SerializeToElement(ok.Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal("image", body.GetProperty("kind").GetString());
        Assert.Equal("image/png", body.GetProperty("contentType").GetString());
        Assert.Equal((640, 480), (body.GetProperty("width").GetInt32(), body.GetProperty("height").GetInt32()));
        var mediaId = body.GetProperty("mediaId").GetString()!;
        var record = await store.GetRecordAsync("tenant-a", "alice", mediaId, Ct);
        Assert.Equal("chat-upload", record!.Source);
        Assert.Null(await store.GetRecordAsync("tenant-a", "bob", mediaId, Ct));
        Assert.Null(await store.GetRecordAsync("tenant-b", "alice", mediaId, Ct));
    }

    [Fact]
    public async Task ATextFileNamedPng_IsRefusedWith415()
    {
        var (controller, store) = Create(files: Files(Encoding.UTF8.GetBytes("this is not an image")));

        var result = await controller.Upload(Ct);

        Assert.Equal(415, Status(result));
        Assert.Equal("image_type_not_supported", Code(result));
        Assert.Empty(await store.ListAsync("tenant-a", "alice", Ct));
    }

    [Fact]
    public async Task ARefusalNamesItsOwnCode()
    {
        Assert.Equal("image_dimensions", Code(await Create(files: Files(Png(100, 100))).Controller.Upload(Ct)));
        Assert.Equal("image_trailing_data", Code(await Create(files: Files(Png().Concat(new byte[] { 1 }).ToArray())).Controller.Upload(Ct)));
        Assert.Equal(400, Status(await Create(files: Files(Png(100, 100))).Controller.Upload(Ct)));
    }

    [Fact]
    public async Task AFileOverTheConfiguredLimit_Answers413_BeforeAnythingIsRead()
    {
        var (controller, store) = Create(new UserMediaOptions { MaxImageBytes = 50 }, files: Files(Png()));

        var result = await controller.Upload(Ct);

        Assert.Equal(413, Status(result));
        Assert.Equal("image_too_large", Code(result));
        Assert.Empty(await store.ListAsync("tenant-a", "alice", Ct));
    }

    [Fact]
    public async Task ALargeFileThatIsNotAPicture_IsNotCalledAnImageThatIsTooLarge()
    {
        var files = new FormFileCollection
        {
            new FormFile(new MemoryStream(new byte[100]), 0, 100, "file", "notes.txt") { Headers = new HeaderDictionary(), ContentType = "text/plain" },
        };
        var (controller, _) = Create(new UserMediaOptions { MaxImageBytes = 50 }, files: files);

        var result = await controller.Upload(Ct);

        Assert.Equal(415, Status(result));
        Assert.Equal(UserImageRejectedException.TypeNotSupported, Code(result));
    }

    [Fact]
    public async Task AMalformedMultipartBody_Answers400_Not413()
    {
        var (controller, _) = Create(contentType: null);
        controller.HttpContext.Request.ContentType = "multipart/form-data; boundary=x";
        controller.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("not-a-valid-multipart-stream"));

        var result = await controller.Upload(Ct);

        Assert.Equal(400, Status(result));
        Assert.Equal(UserImageRejectedException.Malformed, Code(result));
    }

    [Fact]
    public async Task NoFile_SeveralFiles_AnEmptyFile_AndABodyThatIsNotAFormAreRefused()
    {
        Assert.Equal("image_one_file", Code(await Create(files: Files()).Controller.Upload(Ct)));
        Assert.Equal("image_one_file", Code(await Create(files: Files(Png(), Png())).Controller.Upload(Ct)));
        Assert.Equal(400, Status(await Create(files: Files([])).Controller.Upload(Ct)));
        Assert.Equal(415, Status(await Create(contentType: null).Controller.Upload(Ct)));
    }

    [Fact]
    public async Task WithoutTheStore_TheRouteIs404_AndWithoutTheSanitizer501()
    {
        var withoutStore = await Create(store: false, files: Files(Png())).Controller.Upload(Ct);
        var withoutSanitizer = await Create(sanitizer: false, files: Files(Png())).Controller.Upload(Ct);

        Assert.Equal(404, Status(withoutStore));
        Assert.Equal("user_media_not_configured", Code(withoutStore));
        Assert.Equal(501, Status(withoutSanitizer));
        Assert.Equal("image_upload_not_configured", Code(withoutSanitizer));
    }

    [Fact]
    public async Task OverTheQuota_TheStoreThrows_AndTheHostHandlerAnswers413()
    {
        // The exception is the host's to map: a catch-all in the controller would turn the quota into a bare 500.
        var (controller, store) = Create(new UserMediaOptions { MaxItemsPerUser = 1 }, files: Files(Png()));
        await store.PutAsync("tenant-a", "alice", new UserMediaPutRequest("image/png", 1, "t"), new MemoryStream([1]), Ct);

        var thrown = await Assert.ThrowsAsync<UserMediaQuotaExceededException>(() => controller.Upload(Ct));

        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        Assert.True(await new UserMediaQuotaExceededExceptionHandler().TryHandleAsync(http, thrown, Ct));
        Assert.Equal(413, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        Assert.Contains("user_media_quota_exceeded", await new StreamReader(http.Response.Body).ReadToEndAsync(Ct), StringComparison.Ordinal);
        Assert.Single(await store.ListAsync("tenant-a", "alice", Ct));
    }

    [Fact]
    public void TheRouteHasItsOwnRateLimitPolicy_AndTheHostRegistersIt()
    {
        var policy = typeof(UserMediaController).GetMethod(nameof(UserMediaController.Upload))!
            .GetCustomAttributes<EnableRateLimitingAttribute>().Single();
        Assert.Equal("lari-media-upload", policy.PolicyName);
        Assert.Equal(LariRateLimitPolicyNames.MediaUploadPolicy, policy.PolicyName);
        Assert.NotEqual(LariRateLimitPolicyNames.FileUploadPolicy, policy.PolicyName);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariCoreRateLimiting();
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<RateLimiterOptions>>().Value;
        var registered = typeof(RateLimiterOptions).GetProperty("PolicyMap", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .GetValue(options) as System.Collections.IDictionary;
        Assert.NotNull(registered);
        Assert.True(registered!.Contains(LariRateLimitPolicyNames.MediaUploadPolicy));
        Assert.True(registered.Contains(LariRateLimitPolicyNames.FileUploadPolicy));
    }

    [Fact]
    public void TheDocumentUploadRouteIsNotChanged()
    {
        var parse = typeof(FileUploadController).GetMethod(nameof(FileUploadController.UploadAndParse))!;
        Assert.Equal(LariRateLimitPolicyNames.FileUploadPolicy, parse.GetCustomAttributes<EnableRateLimitingAttribute>().Single().PolicyName);
    }
}
