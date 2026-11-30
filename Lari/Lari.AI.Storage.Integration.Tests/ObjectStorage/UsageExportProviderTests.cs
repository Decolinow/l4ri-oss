using System.Text;
using Amazon.S3.Model;
using Google.Cloud.Storage.V1;
using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Azure.Blob.Infrastructure;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Google.Gcs.Infrastructure;
using Lari.AI.Storage.Ports;
using Xunit;

namespace Lari.AI.Storage.Integration.Tests;

/// <summary>
/// Needs Docker (or LARI_TEST_* external endpoints): the usage export writes Hive-style keys (<c>dataset=ledger/date=2026-11-25</c>,
/// with <c>=</c> in the path) and a manifest next to the part files. This holds every cloud provider to that layout: a binary part
/// file round-trips byte for byte, the manifest overwrites in place, and a prefix listing returns exactly the day's keys. The cases
/// skip when no S3-compatible, Azurite or fake-GCS endpoint is reachable.
/// </summary>
public sealed class UsageExportProviderTests
{
    private const string Part = "usage/v1/dataset=ledger/date=2026-11-25/part-000001.parquet";
    private const string Manifest = "usage/v1/_manifest/date=2026-11-25.json";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task S3_KeepsTheExportLayout()
    {
        var client = await StorageIntegrationInfrastructure.TryConnectS3Async();
        if (client is null)
        {
            Assert.Skip("No S3-compatible endpoint is reachable (needs Docker).");
            return;
        }

        var bucket = $"lari-it-{Guid.NewGuid():N}";
        await client.PutBucketAsync(bucket, Ct);
        try
        {
            await AssertLayoutAsync(new S3ObjectStorage(new AwsS3StorageOptions
            {
                Bucket = bucket,
                ServiceUrl = StorageIntegrationInfrastructure.S3Endpoint,
                ForcePathStyle = true,
                AccessKeyId = StorageIntegrationInfrastructure.S3AccessKey,
                SecretAccessKey = StorageIntegrationInfrastructure.S3SecretKey,
            }));
        }
        finally
        {
            try
            {
                var listing = await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket }, Ct);
                foreach (var obj in listing.S3Objects)
                {
                    await client.DeleteObjectAsync(bucket, obj.Key, Ct);
                }

                await client.DeleteBucketAsync(bucket, Ct);
            }
            catch
            {
            }

            client.Dispose();
        }
    }

    [Fact]
    public async Task AzureBlob_KeepsTheExportLayout()
    {
        var service = await StorageIntegrationInfrastructure.TryConnectAzureBlobAsync();
        if (service is null)
        {
            Assert.Skip("Azurite is not reachable (needs Docker).");
            return;
        }

        var container = $"lari-it-{Guid.NewGuid():N}";
        try
        {
            await AssertLayoutAsync(new AzureBlobObjectStorage(new AzureBlobStorageOptions
            {
                Container = container,
                ConnectionString = StorageIntegrationInfrastructure.AzureBlobConnectionString,
            }));
        }
        finally
        {
            try
            {
                await service.GetBlobContainerClient(container).DeleteIfExistsAsync(cancellationToken: Ct);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task Gcs_KeepsTheExportLayout()
    {
        if (!await StorageIntegrationInfrastructure.TryConnectGcsAsync())
        {
            Assert.Skip("fake-gcs-server is not reachable (needs Docker).");
            return;
        }

        var prior = Environment.GetEnvironmentVariable("STORAGE_EMULATOR_HOST");
        Environment.SetEnvironmentVariable(
            "STORAGE_EMULATOR_HOST",
            $"http://{StorageIntegrationInfrastructure.GcsHost}:{StorageIntegrationInfrastructure.GcsPort}");
        var bucket = $"lari-it-{Guid.NewGuid():N}";
        var options = new GcsStorageOptions { Bucket = bucket, ProjectId = "lari-test-project" };
        StorageClient? client = null;
        try
        {
            client = GcsObjectStorage.CreateClient(options);
            await client.CreateBucketAsync("lari-test-project", bucket, cancellationToken: Ct);
            await AssertLayoutAsync(new GcsObjectStorage(options));
        }
        finally
        {
            try
            {
                if (client is not null)
                {
                    await foreach (var obj in client.ListObjectsAsync(bucket))
                    {
                        await client.DeleteObjectAsync(bucket, obj.Name, cancellationToken: Ct);
                    }

                    await client.DeleteBucketAsync(bucket, cancellationToken: Ct);
                }
            }
            catch
            {
            }

            client?.Dispose();
            Environment.SetEnvironmentVariable("STORAGE_EMULATOR_HOST", prior);
        }
    }

    private static async Task AssertLayoutAsync(IObjectStorage storage)
    {
        // Parquet starts and ends with PAR1 and holds arbitrary bytes: nothing may re-encode them.
        var bytes = new byte[4096];
        new Random(7).NextBytes(bytes);
        "PAR1"u8.CopyTo(bytes);
        "PAR1"u8.CopyTo(bytes.AsSpan(bytes.Length - 4));

        await storage.PutAsync(new StoredObject(Part, bytes, "application/vnd.apache.parquet", bytes.Length, null), Ct);
        var v1 = Encoding.UTF8.GetBytes("{\"version\":1}");
        await storage.PutAsync(new StoredObject(Manifest, v1, "application/json", v1.Length, null), Ct);
        var v2 = Encoding.UTF8.GetBytes("{\"version\":2}");
        await storage.PutAsync(new StoredObject(Manifest, v2, "application/json", v2.Length, null), Ct);

        var read = await storage.GetAsync(Part, Ct);
        Assert.NotNull(read);
        Assert.Equal(bytes, read.Content.ToArray());

        var manifest = await storage.GetAsync(Manifest, Ct);
        Assert.Equal("{\"version\":2}", Encoding.UTF8.GetString(manifest!.Content.ToArray()));

        var keys = await storage.ListAsync("usage/v1/", Ct);
        Assert.Equal([Manifest, Part], keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal([Part], (await storage.ListAsync("usage/v1/dataset=ledger/date=2026-11-25/", Ct)).ToArray());
    }
}
