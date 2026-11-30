using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Google.Gcs.Infrastructure;
using Xunit;

namespace Lari.AI.Storage.Google.Gcs.Tests.Infrastructure;

/// <summary>
/// URL signing needs an actual private key, so this generates a
/// throwaway (non-real) RSA service-account key file — signing itself is a
/// local computation with no network access, matching the S3/Azure
/// equivalents.
/// </summary>
public sealed class GcsObjectStoragePublicUrlTests : IDisposable
{
    private readonly string _credentialsPath = Path.Combine(Path.GetTempPath(), $"lari-gcs-test-{Guid.NewGuid():N}.json");

    public GcsObjectStoragePublicUrlTests()
    {
        File.WriteAllText(_credentialsPath, CreateFakeServiceAccountJson());
    }

    [Fact]
    public async Task TryGetPublicUrlAsync_WithJsonCredentialsConfigured_ReturnsSignedUrl()
    {
        using var storage = new GcsObjectStorage(new GcsStorageOptions
        {
            Bucket = "test-bucket",
            JsonCredentialsPath = _credentialsPath,
        });

        var url = await storage.TryGetPublicUrlAsync("videos/clip-1.mp4", TimeSpan.FromMinutes(15), TestContext.Current.CancellationToken);

        Assert.NotNull(url);
        Assert.Contains("test-bucket", url);
        Assert.Contains("videos/clip-1.mp4", url);
        Assert.Contains("Signature", url, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TryGetPublicUrlAsync_WithoutJsonCredentials_ReturnsNullInsteadOfThrowing()
    {
        using var storage = new GcsObjectStorage(new GcsStorageOptions { Bucket = "test-bucket" });

        var url = await storage.TryGetPublicUrlAsync("videos/clip-1.mp4", TimeSpan.FromMinutes(15), TestContext.Current.CancellationToken);

        Assert.Null(url);
    }

    [Fact]
    public async Task TryGetPublicUrlAsync_WithInvalidKey_ThrowsArgumentBeforeSigning()
    {
        using var storage = new GcsObjectStorage(new GcsStorageOptions
        {
            Bucket = "test-bucket",
            JsonCredentialsPath = _credentialsPath,
        });

        await Assert.ThrowsAsync<ArgumentException>(
            () => storage.TryGetPublicUrlAsync("../escape.bin", TimeSpan.FromMinutes(15), TestContext.Current.CancellationToken));
    }

    public void Dispose()
    {
        if (File.Exists(_credentialsPath))
        {
            File.Delete(_credentialsPath);
        }
    }

    private static string CreateFakeServiceAccountJson()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportPkcs8PrivateKeyPem();

        return JsonSerializer.Serialize(new
        {
            type = "service_account",
            project_id = "lari-test-project",
            private_key_id = "test-key-id",
            private_key = privateKeyPem,
            client_email = "lari-test@lari-test-project.iam.gserviceaccount.com",
            client_id = "000000000000000000000",
            auth_uri = "https://accounts.google.com/o/oauth2/auth",
            token_uri = "https://oauth2.googleapis.com/token",
            auth_provider_x509_cert_url = "https://www.googleapis.com/oauth2/v1/certs",
            client_x509_cert_url = "https://www.googleapis.com/robot/v1/metadata/x509/lari-test%40lari-test-project.iam.gserviceaccount.com"
        });
    }
}
