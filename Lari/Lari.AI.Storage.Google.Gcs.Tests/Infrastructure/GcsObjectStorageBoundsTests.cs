using System.Net;
using System.Text;
using Google.Apis.Http;
using Google.Cloud.Storage.V1;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Google.Gcs.Infrastructure;
using Xunit;

namespace Lari.AI.Storage.Google.Gcs.Tests.Infrastructure;

/// <summary>Bounds of the listing and of the buffered read, over a fake transport (no network).</summary>
public sealed class GcsObjectStorageBoundsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static GcsObjectStorage Storage(Handler handler, int maxKeys = 3, long maxBytes = 10)
        => new(
            new GcsStorageOptions { Bucket = "b", MaxListedKeys = maxKeys, MaxBufferedReadBytes = maxBytes },
            new StorageClientBuilder
            {
                BaseUri = "http://storage.test/storage/v1/",
                UnauthenticatedAccess = true,
                HttpClientFactory = new FakeFactory(handler),
            }.Build());

    [Theory]
    [InlineData("../other/")]
    [InlineData("a/../b")]
    public async Task AnUnsafeListPrefixIsRefusedBeforeAnyRequest(string prefix)
    {
        var handler = new Handler(new byte[0]);

        await Assert.ThrowsAsync<ArgumentException>(() => Storage(handler).ListAsync(prefix, Ct));

        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task AListingWithinTheLimitIsReturned()
    {
        var handler = new Handler(new byte[0]) { Pages = 1 };

        Assert.Equal(["k1", "l1"], await Storage(handler).ListAsync("a/", Ct));
    }

    [Fact]
    public async Task AListingOverTheLimitFailsInsteadOfGrowing()
    {
        var handler = new Handler(new byte[0]) { Pages = 50 };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Storage(handler).ListAsync("a/", Ct));

        Assert.Equal(2, handler.ListRequests);
    }

    [Fact]
    public async Task AFirstPageWithOnlyTheExcludedKeyDoesNotMakeTheStoreEmpty()
    {
        var handler = new Handler(new byte[0]) { Pages = 2, FirstPage = ["marker"] };

        Assert.Equal("k2", await Storage(handler).FindAnyObjectKeyAsync("marker", Ct));
    }

    [Fact]
    public async Task TheTypeAndSizeOfAnObjectAreReadWithoutItsContent()
    {
        var handler = new Handler(new byte[100]);

        var info = await ((Lari.AI.Storage.Ports.IObjectStorage)Storage(handler)).GetInfoAsync("big", Ct);

        Assert.Equal(("application/octet-stream", 100L), (info!.ContentType, info.SizeBytes));
        Assert.Equal(0, handler.Downloads);
    }

    [Fact]
    public async Task AnObjectWhoseSizeIsOverTheLimitIsNotDownloaded()
    {
        var handler = new Handler(new byte[100]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Storage(handler).GetAsync("big", Ct));

        Assert.Equal(0, handler.Downloads);
    }

    [Fact]
    public async Task ADownloadThatOutgrowsItsDeclaredSizeIsStopped()
    {
        var handler = new Handler(new byte[100]) { DeclaredSize = 5 };

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Storage(handler).GetAsync("grew", Ct));
    }

    [Fact]
    public async Task AnObjectWithinTheBufferedReadLimitIsReturned()
    {
        var handler = new Handler([1, 2, 3]);

        var stored = await Storage(handler).GetAsync("small", Ct);

        Assert.Equal([1, 2, 3], stored!.Content);
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
    }

    private sealed class Handler(byte[] data) : HttpMessageHandler
    {
        public int Pages { get; init; } = 1;
        public string[]? FirstPage { get; init; }
        public long? DeclaredSize { get; init; }
        public int Requests { get; private set; }
        public int ListRequests { get; private set; }
        public int Downloads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var uri = request.RequestUri!;
            if (uri.Query.Contains("alt=media", StringComparison.Ordinal))
            {
                Downloads++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
            }

            string json;
            if (uri.AbsolutePath.EndsWith("/o", StringComparison.Ordinal))
            {
                var page = ++ListRequests;
                var next = page < Pages ? ",\"nextPageToken\":\"next\"" : string.Empty;
                var names = page == 1 && FirstPage is not null ? FirstPage : [$"k{page}", $"l{page}"];
                var items = string.Join(",", names.Select(name => $"{{\"name\":\"{name}\"}}"));
                json = $"{{\"kind\":\"storage#objects\",\"items\":[{items}]{next}}}";
            }
            else
            {
                json = $"{{\"kind\":\"storage#object\",\"name\":\"o\",\"size\":\"{DeclaredSize ?? data.Length}\",\"contentType\":\"application/octet-stream\"}}";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
