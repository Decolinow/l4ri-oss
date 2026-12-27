using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Application;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.LinkedIn.Infrastructure;
using Lari.AI.Social.LinkedIn.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.LinkedIn.Tests;

public sealed class LinkedInImagePublishTests
{
    private const string Registered = """{"value":{"asset":"urn:li:digitalmediaAsset:A1","uploadMechanism":{"com.linkedin.digitalmedia.uploading.MediaUploadHttpRequest":{"uploadUrl":"https://www.linkedin.com/dms-uploads/A1"}}}}""";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1];

    [Fact]
    public async Task AnImageIsRegisteredUploadedAndThenPublished()
    {
        var handler = new Handler(_ => HttpStatusCode.Created);
        var result = await Adapter(handler, Png).PublishAsync(Content(), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(["POST /v2/assets", "PUT /dms-uploads/A1", "POST /v2/ugcPosts"], handler.Calls);
        Assert.Contains("\"shareMediaCategory\":\"IMAGE\"", handler.LastBody);
        Assert.Contains("urn:li:digitalmediaAsset:A1", handler.LastBody);
        Assert.Contains("A red bike", handler.LastBody);
    }

    [Fact]
    public async Task AnImageOverTheLimitSendsNothing()
    {
        var handler = new Handler(_ => HttpStatusCode.Created);
        var big = new byte[LinkedInImage.MaxBytes + 1];
        Png.CopyTo(big, 0);

        var result = await Adapter(handler, big).PublishAsync(Content(), CancellationToken.None);

        Assert.Equal("image_too_large", result.ErrorCode);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task AFileThatIsNotAnImageSendsNothing()
    {
        var handler = new Handler(_ => HttpStatusCode.Created);

        var result = await Adapter(handler, [1, 2, 3]).PublishAsync(Content(), CancellationToken.None);

        Assert.Equal("unsupported_media_type", result.ErrorCode);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task AFailedUploadPublishesNothingAndMayBeRetried()
    {
        var handler = new Handler(request => request.Method == HttpMethod.Put ? HttpStatusCode.BadGateway : HttpStatusCode.Created);

        var result = await Adapter(handler, Png).PublishAsync(Content(), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.Retryable);
        Assert.DoesNotContain("POST /v2/ugcPosts", handler.Calls);
    }

    [Fact]
    public async Task ALostAnswerToThePostRequestIsOutcomeUnknownAndNotRetryable()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath == "/v2/ugcPosts"
            ? throw new HttpRequestException(HttpRequestError.ResponseEnded, "reset")
            : HttpStatusCode.Created);

        var result = await Adapter(handler, Png).PublishAsync(Content(), CancellationToken.None);

        Assert.Equal(LinkedInErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
    }

    private static PublishableContent Content() => new(
        "linkedin", "hello", ["content/a.png"], IdempotencyKey: "k-1", TenantId: "tenant-1",
        PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.LinkedIn.AltText] = "A red bike" });

    private static LinkedInContentPublishingAdapter Adapter(Handler handler, byte[] file)
    {
        var client = new LinkedInApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com") },
            Options.Create(new LinkedInOptions { AccessToken = "token", AuthorUrn = "urn:li:organization:1" }));
        return new LinkedInContentPublishingAdapter(client, storageResolver: new Resolver(new OneFile(file)));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpStatusCode> status) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public string LastBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            LastBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = new HttpResponseMessage(status(request))
            {
                Content = new StringContent(request.RequestUri.AbsolutePath == "/v2/assets" ? Registered : "{}")
            };
            response.Headers.Add("x-restli-id", "urn:li:share:1");
            return response;
        }
    }

    private sealed class Resolver(IObjectStorage storage) : IStorageUsageResolver
    {
        public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
            => Task.FromResult(storage);
    }

    private sealed class OneFile(byte[] bytes) : IObjectStorage
    {
        public string ProviderName => "one-file";
        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default) => Task.FromResult(obj.Key);
        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult<StoredObject?>(new StoredObject(key, bytes, "image/png", bytes.Length));
        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<string>>([]);
    }
}
