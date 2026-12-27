using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Azure.Blob.Infrastructure;
using Lari.AI.Storage.Domain;
using Xunit;

namespace Lari.AI.Storage.Azure.Blob.Tests.Infrastructure;

/// <summary>What is read and written beside the content of a blob, over a fake transport (no network).</summary>
public sealed class AzureBlobObjectStorageMetadataTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AzureBlobObjectStorage Storage(Handler handler)
        => new(
            new AzureBlobStorageOptions
            {
                Container = "c",
                ConnectionString = "BlobEndpoint=http://storage.test/acct;AccountName=acct;AccountKey=dGVzdA==",
            },
            new BlobClientOptions { Transport = new HttpClientTransport(handler) });

    [Fact]
    public async Task TheTypeAndSizeOfAnObjectAreReadWithoutItsContent()
    {
        var handler = new Handler();

        var info = await ((Lari.AI.Storage.Ports.IObjectStorage)Storage(handler)).GetInfoAsync("a/video.mp4", Ct);

        Assert.Equal(("video/mp4", 5L), (info!.ContentType, info.SizeBytes));
        Assert.Equal(0, handler.ContentReads);
    }

    [Theory]
    [InlineData("relat\u00f3rio 100%.pdf")]
    [InlineData("report%20final.pdf")]
    public async Task AFileNameComesBackAsItWasGiven(string fileName)
    {
        var handler = new Handler();
        var storage = Storage(handler);

        await storage.PutAsync(new StoredObject("a/file", [1], "application/pdf", 1, fileName), Ct);

        Assert.All(handler.Metadata.Values, value => Assert.True(value.All(char.IsAscii), value));
        Assert.Equal(fileName, (await storage.GetAsync("a/file", Ct))!.FileName);
        Assert.Equal(fileName, (await ((Lari.AI.Storage.Ports.IObjectStorage)storage).GetInfoAsync("a/file", Ct))!.FileName);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Dictionary<string, string> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ContentReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response;
            if (request.Method == HttpMethod.Put)
            {
                foreach (var header in request.Headers.Where(header => header.Key.StartsWith("x-ms-meta-", StringComparison.OrdinalIgnoreCase)))
                {
                    Metadata[header.Key] = string.Join(",", header.Value);
                }

                response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new ByteArrayContent([]) };
            }
            else
            {
                var head = request.Method == HttpMethod.Head;
                if (!head) ContentReads++;
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(head ? [] : [1, 2, 3, 4, 5]) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                if (head) response.Content.Headers.ContentLength = 5;
                response.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
                foreach (var pair in Metadata) response.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }

            response.Headers.ETag = new EntityTagHeaderValue("\"1\"");
            response.Content.Headers.LastModified = DateTimeOffset.UnixEpoch;
            return Task.FromResult(response);
        }
    }
}
