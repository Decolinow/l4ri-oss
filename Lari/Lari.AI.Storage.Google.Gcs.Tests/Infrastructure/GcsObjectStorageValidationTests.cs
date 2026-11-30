using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Google.Gcs.Infrastructure;
using Xunit;

namespace Lari.AI.Storage.Google.Gcs.Tests.Infrastructure;

public sealed class GcsObjectStorageValidationTests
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

    [Fact]
    public void Constructor_MissingBucket_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => new GcsObjectStorage(new GcsStorageOptions()));

        Assert.Contains("Bucket", ex.Message);
    }

    [Fact]
    public void CreateClient_EmulatorHost_Wins()
    {
        var prior = Environment.GetEnvironmentVariable("STORAGE_EMULATOR_HOST");
        try
        {
            Environment.SetEnvironmentVariable("STORAGE_EMULATOR_HOST", "http://gcs-emulator.invalid:4443");
            using var client = GcsObjectStorage.CreateClient(new GcsStorageOptions
            {
                Bucket = "test-bucket",
                JsonCredentialsPath = "C:\\definitely\\missing\\credentials.json",
            });

            Assert.NotNull(client);
        }
        finally
        {
            Environment.SetEnvironmentVariable("STORAGE_EMULATOR_HOST", prior);
        }
    }

    private static GcsObjectStorage CreateStorage()
        => new(new GcsStorageOptions { Bucket = "test-bucket" });
}
