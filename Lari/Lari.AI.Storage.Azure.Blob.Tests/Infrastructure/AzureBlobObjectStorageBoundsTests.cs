using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Azure.Blob.Infrastructure;
using Xunit;

namespace Lari.AI.Storage.Azure.Blob.Tests.Infrastructure;

/// <summary>Bounds of the listing and of the buffered read, over a fake transport (no network).</summary>
public sealed class AzureBlobObjectStorageBoundsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AzureBlobObjectStorage Storage(Handler handler, int maxKeys = 3, long maxBytes = 10)
        => new(
            new AzureBlobStorageOptions
            {
                Container = "c",
                ConnectionString = "BlobEndpoint=http://storage.test/acct;AccountName=acct;AccountKey=dGVzdA==",
                MaxListedKeys = maxKeys,
                MaxBufferedReadBytes = maxBytes,
            },
            new BlobClientOptions { Transport = new HttpClientTransport(handler) });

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnObjectOverTheBufferedReadLimitIsRefused(bool declaresLength)
    {
        var handler = new Handler(new byte[100]) { DeclaresLength = declaresLength };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Storage(handler).GetAsync("a/big", Ct));
    }

    [Fact]
    public async Task AnObjectWithinTheBufferedReadLimitIsReturned()
    {
        var handler = new Handler([1, 2, 3]);

        var stored = await Storage(handler).GetAsync("a/small", Ct);

        Assert.Equal([1, 2, 3], stored!.Content);
    }

    private sealed class Handler(byte[] blob) : HttpMessageHandler
    {
        public int Pages { get; init; } = 1;
        public string[]? FirstPage { get; init; }
        public bool DeclaresLength { get; init; } = true;
        public int Requests { get; private set; }
        public int ListRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var query = request.RequestUri!.Query;
            HttpResponseMessage response;
            if (request.Method == HttpMethod.Put)
            {
                response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new ByteArrayContent([]) };
            }
            else if (query.Contains("comp=list", StringComparison.Ordinal))
            {
                var page = ++ListRequests;
                var marker = page < Pages ? "next" : string.Empty;
                var names = page == 1 && FirstPage is not null ? FirstPage : [$"k{page}", $"l{page}"];
                var blobs = string.Concat(names.Select(name => $"<Blob><Name>{name}</Name><Properties/></Blob>"));
                var xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><EnumerationResults ServiceEndpoint=\"http://storage.test/acct\" ContainerName=\"c\"><Blobs>{blobs}</Blobs><NextMarker>{marker}</NextMarker></EnumerationResults>";
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };
            }
            else
            {
                HttpContent content = DeclaresLength ? new ByteArrayContent(blob) : new StreamContent(new ForwardOnlyStream(blob));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                response.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
            }

            response.Headers.ETag = new EntityTagHeaderValue("\"1\"");
            response.Content.Headers.LastModified = DateTimeOffset.UnixEpoch;
            return Task.FromResult(response);
        }
    }

    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }
}
