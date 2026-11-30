using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Lari.AI.Storage.Domain;
using Xunit;

namespace Lari.AI.Storage.Aws.S3.Tests.Infrastructure;

public sealed class S3ObjectStorageValidationTests
{
    [Theory]
    [InlineData("../escape.bin")]
    [InlineData("folder/../escape.bin")]
    [InlineData("/absolute/path.bin")]
    [InlineData("folder/./same.bin")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\\..\\b.bin")]
    public async Task InvalidKeys_ThrowArgumentBeforeAnyIo(string key)
    {
        // ServiceUrl points at a dead port: any network attempt would hang or
        // fail differently from an ArgumentException, so reaching the SDK
        // proves the validator runs first.
        using var storage = CreateStorage();

        await Assert.ThrowsAsync<ArgumentException>(
            () => storage.PutAsync(new StoredObject(key, [1], "text/plain", 1), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(
            () => storage.GetAsync(key, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(
            () => storage.DeleteAsync(key, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(
            () => storage.ExistsAsync(key, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(
            () => storage.OpenReadAsync(key, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("folder/name.txt")]
    [InlineData("na..me.bin")]
    [InlineData("contract/1234/obj.bin")]
    public void ValidKeys_PassTheSharedBoundary(string key)
    {
        Assert.Equal(key, StorageKeyValidator.Validate(key));
    }

    [Fact]
    public void Constructor_MissingBucket_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => new S3ObjectStorage(new AwsS3StorageOptions
            {
                ServiceUrl = "http://127.0.0.1:9",
                AccessKeyId = "x",
                SecretAccessKey = "y",
            }));

        Assert.Contains("Bucket", ex.Message);
    }

    [Fact]
    public void CreateClient_ExactlyOneCredential_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => S3ObjectStorage.CreateClient(new AwsS3StorageOptions
            {
                Bucket = "test-bucket",
                AccessKeyId = "only-an-access-key",
            }));

        Assert.Contains("AccessKeyId", ex.Message);
    }

    [Fact]
    public void CreateClient_NoCredentials_UsesDefaultChain()
    {
        using var client = S3ObjectStorage.CreateClient(new AwsS3StorageOptions { Bucket = "test-bucket" });

        Assert.NotNull(client);
    }

    private static S3ObjectStorage CreateStorage()
        => new(new AwsS3StorageOptions
        {
            Bucket = "test-bucket",
            ServiceUrl = "http://127.0.0.1:9",
            ForcePathStyle = true,
            AccessKeyId = "x",
            SecretAccessKey = "y",
        });
}
