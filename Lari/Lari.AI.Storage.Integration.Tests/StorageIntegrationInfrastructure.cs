using Amazon.Runtime;
using Amazon.S3;
using Azure.Storage.Blobs;

namespace Lari.AI.Storage.Integration.Tests;

internal static class StorageIntegrationInfrastructure
{
    // No external endpoint has a built-in value: a service is used only when its LARI_TEST_*
    // variable is set explicitly. These keys belong to the disposable S3Mock container only.
    public const string ContainerS3AccessKey = "minioadmin";
    public const string ContainerS3SecretKey = "minioadmin";

    private static string? _s3Endpoint;
    private static string? _s3AccessKey;
    private static string? _s3SecretKey;
    private static string? _gcsHost;
    private static int? _gcsPort;
    private static string? _azureBlobConnectionString;

    public static string S3Endpoint =>
        _s3Endpoint
        ?? Environment.GetEnvironmentVariable("LARI_TEST_S3_ENDPOINT")
        ?? string.Empty;

    public static string S3AccessKey =>
        _s3AccessKey
        ?? Environment.GetEnvironmentVariable("LARI_TEST_S3_ACCESS_KEY")
        ?? string.Empty;

    public static string S3SecretKey =>
        _s3SecretKey
        ?? Environment.GetEnvironmentVariable("LARI_TEST_S3_SECRET_KEY")
        ?? string.Empty;

    public static string GcsHost =>
        _gcsHost
        ?? Environment.GetEnvironmentVariable("LARI_TEST_GCS_HOST")
        ?? string.Empty;

    public static int GcsPort =>
        _gcsPort
        ?? (int.TryParse(Environment.GetEnvironmentVariable("LARI_TEST_GCS_PORT"), out var port)
            ? port
            : 0);

    public static string AzureBlobConnectionString =>
        _azureBlobConnectionString
        ?? Environment.GetEnvironmentVariable("LARI_TEST_AZURE_BLOB")
        ?? string.Empty;

    public static bool IsS3Configured =>
        !string.IsNullOrWhiteSpace(S3Endpoint)
        && !string.IsNullOrWhiteSpace(S3AccessKey)
        && !string.IsNullOrWhiteSpace(S3SecretKey);

    public static bool IsGcsConfigured => !string.IsNullOrWhiteSpace(GcsHost) && GcsPort > 0;

    public static bool IsAzureBlobConfigured => !string.IsNullOrWhiteSpace(AzureBlobConnectionString);

    internal static void UseS3(string endpoint, string accessKey, string secretKey)
    {
        _s3Endpoint = endpoint;
        _s3AccessKey = accessKey;
        _s3SecretKey = secretKey;
    }

    internal static void UseGcs(string host, int port)
    {
        _gcsHost = host;
        _gcsPort = port;
    }

    internal static void UseAzureBlob(string connectionString)
        => _azureBlobConnectionString = connectionString;

    public static async Task<IAmazonS3?> TryConnectS3Async()
    {
        if (!IsS3Configured)
        {
            return null;
        }

        // The first request of a cold s3mock (a JVM) can take longer than a few seconds while the other providers' cases start too,
        // so an unreachable answer is tried again before the cases are skipped.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            IAmazonS3? client = null;
            try
            {
                client = new AmazonS3Client(
                    new BasicAWSCredentials(S3AccessKey, S3SecretKey),
                    new AmazonS3Config
                    {
                        ServiceURL = S3Endpoint,
                        ForcePathStyle = true,
                        MaxErrorRetry = 0,
                        Timeout = TimeSpan.FromSeconds(15),
                    });
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await client.ListBucketsAsync(cts.Token);
                return client;
            }
            catch
            {
                client?.Dispose();
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        return null;
    }

    public static async Task<bool> TryConnectGcsAsync()
    {
        if (!IsGcsConfigured)
        {
            return false;
        }

        try
        {
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var response = await httpClient.GetAsync($"http://{GcsHost}:{GcsPort}/storage/v1/b");
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<BlobServiceClient?> TryConnectAzureBlobAsync()
    {
        if (!IsAzureBlobConfigured)
        {
            return null;
        }

        BlobServiceClient? client = null;
        try
        {
            client = new BlobServiceClient(AzureBlobConnectionString);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await foreach (var _ in client.GetBlobContainersAsync(cancellationToken: cts.Token))
            {
                break;
            }

            return client;
        }
        catch
        {
            return null;
        }
    }
}
