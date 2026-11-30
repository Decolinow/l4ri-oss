using Azure.Storage.Blobs;
using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Azure.Blob.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.ContractTests;

namespace Lari.AI.Storage.Azure.Blob.Tests.Infrastructure;

/// <summary>
/// Runs the shared <see cref="ObjectStorageContractTests"/> suite against the
/// Azure Blob adapter. Backed by an emulator or account only when
/// <c>LARI_TEST_AZURE_BLOB_CONNECTION</c> is set explicitly (there is no
/// built-in endpoint); the contract base skips every test when it is unset or
/// the service is unreachable, so the default suite has no network/credential
/// dependency.
/// </summary>
public sealed class AzureBlobObjectStorageContractTests : ObjectStorageContractTests
{
    private BlobServiceClient? _service;
    private string? _containerName;
    private AzureBlobObjectStorage? _storage;

    protected override async Task<IObjectStorage?> CreateStorageAsync()
    {
        var connection = Env("LARI_TEST_AZURE_BLOB_CONNECTION");
        if (connection is null)
        {
            return null;
        }

        var service = new BlobServiceClient(connection, new BlobClientOptions { Retry = { MaxRetries = 0 } });
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await foreach (var _ in service.GetBlobContainersAsync(cancellationToken: cts.Token).ConfigureAwait(false))
            {
                break;
            }
        }
        catch
        {
            return null;
        }

        _service = service;
        _containerName = $"lari-test-{Guid.NewGuid():N}";
        _storage = new AzureBlobObjectStorage(new AzureBlobStorageOptions
        {
            Container = _containerName,
            ConnectionString = connection,
        });
        return _storage;
    }

    protected override async ValueTask DisposeStorageAsync()
    {
        _storage?.Dispose();
        _storage = null;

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

    protected override string UnavailableReason =>
        "Set LARI_TEST_AZURE_BLOB_CONNECTION to run against an Azure Blob emulator or account.";

    private static string? Env(string name)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
