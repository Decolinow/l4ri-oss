using Google.Cloud.Storage.V1;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Google.Gcs.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.ContractTests;

namespace Lari.AI.Storage.Google.Gcs.Tests.Infrastructure;

/// <summary>
/// Runs the shared <see cref="ObjectStorageContractTests"/> suite against the
/// GCS adapter. Backed by a fake-gcs-server emulator only when
/// <c>LARI_TEST_GCS_ENDPOINT</c> is set explicitly (there is no built-in
/// endpoint; it is surfaced to the SDK via <c>STORAGE_EMULATOR_HOST</c>); the
/// contract base skips every test when it is unset or the emulator is
/// unreachable, so the default suite has no network/credential dependency.
/// </summary>
public sealed class GcsObjectStorageContractTests : ObjectStorageContractTests
{
    private StorageClient? _client;
    private string? _bucket;
    private GcsObjectStorage? _storage;

    protected override async Task<IObjectStorage?> CreateStorageAsync()
    {
        var emulator = Env("LARI_TEST_GCS_ENDPOINT");
        if (emulator is null)
        {
            return null;
        }

        Environment.SetEnvironmentVariable("STORAGE_EMULATOR_HOST", emulator);

        var bucket = $"lari-test-{Guid.NewGuid():N}";
        var client = GcsObjectStorage.CreateClient(new GcsStorageOptions { Bucket = bucket });
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.CreateBucketAsync("test", bucket, cancellationToken: cts.Token);
        }
        catch
        {
            client.Dispose();
            return null;
        }

        _client = client;
        _bucket = bucket;
        _storage = new GcsObjectStorage(new GcsStorageOptions { Bucket = bucket });
        return _storage;
    }

    protected override async ValueTask DisposeStorageAsync()
    {
        if (_client is null || _bucket is null)
        {
            return;
        }

        try
        {
            await foreach (var obj in _client.ListObjectsAsync(_bucket))
            {
                await _client.DeleteObjectAsync(_bucket, obj.Name);
            }

            await _client.DeleteBucketAsync(_bucket);
        }
        catch
        {
        }
        finally
        {
            _client.Dispose();
            _client = null;
        }

        _storage?.Dispose();
        _storage = null;
    }

    protected override string UnavailableReason =>
        "Set LARI_TEST_GCS_ENDPOINT to run against a GCS emulator.";

    private static string? Env(string name)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
