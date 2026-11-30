using Google.Cloud.Storage.V1;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Google.Gcs.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.ContractTests;

namespace Lari.AI.Storage.Integration.Tests;

/// <summary>Runs the shared storage contract against GCS or fake-gcs-server.</summary>
public sealed class GcsObjectStorageIntegrationTests : ObjectStorageContractTests
{
    private string? _priorEmulatorHost;
    private StorageClient? _client;
    private string? _bucket;

    protected override async Task<IObjectStorage?> CreateStorageAsync()
    {
        if (!await StorageIntegrationInfrastructure.TryConnectGcsAsync())
        {
            return null;
        }

        _priorEmulatorHost = Environment.GetEnvironmentVariable("STORAGE_EMULATOR_HOST");
        Environment.SetEnvironmentVariable(
            "STORAGE_EMULATOR_HOST",
            $"http://{StorageIntegrationInfrastructure.GcsHost}:{StorageIntegrationInfrastructure.GcsPort}");

        _bucket = $"lari-it-{Guid.NewGuid():N}";
        var client = GcsObjectStorage.CreateClient(new GcsStorageOptions
        {
            Bucket = _bucket,
            ProjectId = "lari-test-project",
        });
        await client.CreateBucketAsync("lari-test-project", _bucket);
        _client = client;

        return new GcsObjectStorage(new GcsStorageOptions
        {
            Bucket = _bucket,
            ProjectId = "lari-test-project",
        });
    }

    protected override async ValueTask DisposeStorageAsync()
    {
        try
        {
            if (_client is not null && _bucket is not null)
            {
                await foreach (var obj in _client.ListObjectsAsync(_bucket))
                {
                    await _client.DeleteObjectAsync(_bucket, obj.Name);
                }

                await _client.DeleteBucketAsync(_bucket);
            }
        }
        catch
        {
        }
        finally
        {
            _client?.Dispose();
            _client = null;
            Environment.SetEnvironmentVariable("STORAGE_EMULATOR_HOST", _priorEmulatorHost);
        }
    }
}
