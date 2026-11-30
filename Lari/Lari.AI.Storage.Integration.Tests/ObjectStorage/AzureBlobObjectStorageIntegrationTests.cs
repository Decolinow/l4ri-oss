using Azure.Storage.Blobs;
using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Azure.Blob.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.ContractTests;

namespace Lari.AI.Storage.Integration.Tests;

/// <summary>Runs the shared storage contract against Azure Blob Storage or Azurite.</summary>
public sealed class AzureBlobObjectStorageIntegrationTests : ObjectStorageContractTests
{
    private BlobServiceClient? _service;
    private string? _containerName;

    protected override async Task<IObjectStorage?> CreateStorageAsync()
    {
        var service = await StorageIntegrationInfrastructure.TryConnectAzureBlobAsync();
        if (service is null)
        {
            return null;
        }

        _service = service;
        _containerName = $"lari-it-{Guid.NewGuid():N}";

        return new AzureBlobObjectStorage(new AzureBlobStorageOptions
        {
            Container = _containerName,
            ConnectionString = StorageIntegrationInfrastructure.AzureBlobConnectionString,
        });
    }

    protected override async ValueTask DisposeStorageAsync()
    {
        if (_service is null || _containerName is null)
        {
            return;
        }

        try
        {
            await _service.GetBlobContainerClient(_containerName).DeleteIfExistsAsync();
        }
        catch
        {
        }
        finally
        {
            _service = null;
        }
    }
}
