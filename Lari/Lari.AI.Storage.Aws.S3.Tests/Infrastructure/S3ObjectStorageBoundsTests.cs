using Amazon.S3;
using Amazon.S3.Model;
using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Moq;
using Xunit;

namespace Lari.AI.Storage.Aws.S3.Tests.Infrastructure;

public sealed class S3ObjectStorageBoundsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static S3ObjectStorage Storage(Mock<IAmazonS3> client, int maxKeys = 3, long maxBytes = 10)
        => new(client.Object, new AwsS3StorageOptions { Bucket = "b", MaxListedKeys = maxKeys, MaxBufferedReadBytes = maxBytes });

    [Theory]
    [InlineData("../other/")]
    [InlineData("a/../b")]
    [InlineData("/rooted")]
    public async Task AnUnsafeListPrefixIsRefusedBeforeAnyRequest(string prefix)
    {
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);

        await Assert.ThrowsAsync<ArgumentException>(() => Storage(client).ListAsync(prefix, Ct));
    }

    [Fact]
    public async Task AListingOverTheLimitFailsInsteadOfGrowing()
    {
        var pages = 0;
        var client = new Mock<IAmazonS3>();
        client.Setup(c => c.ListObjectsV2Async(It.IsAny<ListObjectsV2Request>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++pages > 50
                ? new ListObjectsV2Response { S3Objects = [], IsTruncated = false }
                : new ListObjectsV2Response { S3Objects = [new S3Object { Key = "k" + pages }, new S3Object { Key = "l" + pages }], IsTruncated = true, NextContinuationToken = "next" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => Storage(client).ListAsync("a/", Ct));

        Assert.Equal(2, pages);
    }

    [Fact]
    public async Task AnObjectOverTheBufferedReadLimitIsNotRead()
    {
        var body = new MemoryStream(new byte[100]);
        var client = new Mock<IAmazonS3>();
        client.Setup(c => c.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetObjectResponse { ResponseStream = body, ContentLength = 100 });

        var position = -1L;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            try { await Storage(client).GetAsync("a/big", Ct); }
            finally { position = body.CanRead ? body.Position : 0; }
        });

        Assert.Equal(0, position);
    }
}
