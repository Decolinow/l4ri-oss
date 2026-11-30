using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Xunit;

namespace Lari.AI.Storage.Aws.S3.Tests.Infrastructure;

/// <summary>
/// Presigned-URL generation is a local SigV4 computation, so it
/// can be tested with fake credentials and no network access — the same
/// reasoning <see cref="S3ObjectStorageValidationTests"/> already relies on
/// for key-validation tests.
/// </summary>
public sealed class S3ObjectStoragePublicUrlTests
{
    private static S3ObjectStorage CreateStorage()
        => new(new AwsS3StorageOptions
        {
            Bucket = "test-bucket",
            ServiceUrl = "http://127.0.0.1:9",
            ForcePathStyle = true,
            AccessKeyId = "x",
            SecretAccessKey = "y",
        });

    [Fact]
    public async Task TryGetPublicUrlAsync_ReturnsSignedUrlContainingBucketAndKey()
    {
        using var storage = CreateStorage();

        var url = await storage.TryGetPublicUrlAsync("videos/clip-1.mp4", TimeSpan.FromMinutes(15), TestContext.Current.CancellationToken);

        Assert.NotNull(url);
        Assert.Contains("test-bucket", url);
        Assert.Contains("videos/clip-1.mp4", url);
        Assert.Contains("X-Amz-Signature", url, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TryGetPublicUrlAsync_KeepsTheSchemeOfAPlainHttpEndpoint()
    {
        using var storage = CreateStorage();

        var url = await storage.TryGetPublicUrlAsync("a.bin", TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        Assert.StartsWith("http://127.0.0.1:9/", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryGetPublicUrlAsync_UsesHttpsForAnHttpsEndpoint()
    {
        using var storage = new S3ObjectStorage(new AwsS3StorageOptions
        {
            Bucket = "test-bucket",
            ServiceUrl = "https://s3.example.test",
            ForcePathStyle = true,
            AccessKeyId = "x",
            SecretAccessKey = "y",
        });

        var url = await storage.TryGetPublicUrlAsync("a.bin", TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        Assert.StartsWith("https://s3.example.test/", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryGetPublicUrlAsync_WithInvalidKey_ThrowsArgumentBeforeSigning()
    {
        using var storage = CreateStorage();

        await Assert.ThrowsAsync<ArgumentException>(
            () => storage.TryGetPublicUrlAsync("../escape.bin", TimeSpan.FromMinutes(15), TestContext.Current.CancellationToken));
    }
}
