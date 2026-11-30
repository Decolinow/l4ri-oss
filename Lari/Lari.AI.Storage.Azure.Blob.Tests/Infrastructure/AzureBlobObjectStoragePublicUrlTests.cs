using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Azure.Blob.Infrastructure;
using Xunit;

namespace Lari.AI.Storage.Azure.Blob.Tests.Infrastructure;

/// <summary>
/// SAS URL generation is a local computation once the client
/// holds a shared-key credential — the well-known Azurite development
/// account key resolved from the development-storage shortcut qualifies, so
/// this needs no running emulator and no network access.
/// </summary>
public sealed class AzureBlobObjectStoragePublicUrlTests
{
    private static AzureBlobObjectStorage CreateStorage()
        => new(new AzureBlobStorageOptions
        {
            Container = "test-container",
            ConnectionString = "UseDevelopmentStorage=true", // infra-guard: allow (public URL derivation only)
        });

    [Fact]
    public async Task TryGetPublicUrlAsync_WithSharedKeyCredential_ReturnsSasUriContainingBlobName()
    {
        using var storage = CreateStorage();

        var url = await storage.TryGetPublicUrlAsync("videos/clip-1.mp4", TimeSpan.FromMinutes(15), TestContext.Current.CancellationToken);

        Assert.NotNull(url);
        Assert.Contains("videos/clip-1.mp4", url);
        Assert.Contains("sig=", url);
    }

    [Fact]
    public async Task TryGetPublicUrlAsync_WithInvalidKey_ThrowsArgumentBeforeSigning()
    {
        using var storage = CreateStorage();

        await Assert.ThrowsAsync<ArgumentException>(
            () => storage.TryGetPublicUrlAsync("../escape.bin", TimeSpan.FromMinutes(15), TestContext.Current.CancellationToken));
    }
}
