using Amazon.S3;
using Amazon.S3.Model;
using Azure.Storage.Blobs;
using Google.Cloud.Storage.V1;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Azure.Blob.Infrastructure;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Google.Gcs.Infrastructure;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Local.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Storage.Integration.Tests;

/// <summary>
/// The storage layout (BasePath, tenant segment, layout marker, one-key lookup) against a real provider: the same
/// cases run for the local provider and, when its emulator is reachable, for S3 (s3mock), Azure Blob (Azurite) and
/// GCS (fake-gcs-server). A provider that cannot be reached skips its cases. These cases need Docker or explicitly
/// configured emulator endpoints (see the README of this project); they are marked as integration cases and are not
/// part of the offline unit run.
/// </summary>
public abstract class StorageLayoutProviderTests : IAsyncLifetime
{
    private const string MarkerFileName = ".lari-storage-layout.json";
    private const string BasePath = "lari/prod";

    private IObjectStorage? _raw;

    /// <summary>Creates the raw provider over an empty bucket, container or folder, or <c>null</c> when it is not reachable.</summary>
    protected abstract Task<IObjectStorage?> CreateRawAsync();

    protected virtual ValueTask DisposeRawAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _raw = await CreateRawAsync();

    public ValueTask DisposeAsync() => DisposeRawAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected IObjectStorage Raw
    {
        get
        {
            if (_raw is null)
            {
                Assert.Skip("This provider's emulator is not reachable (set LARI_TEST_INFRA_MODE=testcontainers with Docker, or the LARI_TEST_* endpoint variables).");
            }

            return _raw;
        }
    }

    private static StorageLayoutOptions Options(string providerName, string? basePath = BasePath, string? tenantPrefix = null)
    {
        var settings = new Dictionary<string, string?>();
        if (basePath is not null)
        {
            settings[$"Modules:storage:{StorageLayoutOptions.ConfigurationKeyFor(providerName)}:BasePath"] = basePath;
        }

        if (tenantPrefix is not null)
        {
            settings["Modules:storage:TenantPrefix"] = tenantPrefix;
        }

        return StorageLayoutOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    /// <summary>The way a host sees the provider: base path layer from the registry, then the tenant segment.</summary>
    private IObjectStorage Layered(string tenantId, StorageLayoutOptions options)
    {
        var registry = new StorageProviderRegistry([Raw], options);
        return new PrefixedObjectStorage(registry.TryGet(Raw.ProviderName)!, StorageTenantSegment.For(tenantId));
    }

    protected static StoredObject Obj(string key, params byte[] content)
        => new(key, content, "application/octet-stream", content.Length, "file.bin");

    [Fact]
    public async Task BasePathAndTenantSegment_PlaceTheObjectWhereTheLayoutSays_AndNeverLeak()
    {
        var raw = Raw;
        var options = Options(raw.ProviderName);
        var tenantA = Layered("tenant-a", options);
        var tenantB = Layered("tenant-b", options);

        var key = await tenantA.PutAsync(Obj("a/b.bin", 1, 2, 3), Ct);

        Assert.Equal("a/b.bin", key);
        Assert.True(await raw.ExistsAsync("lari/prod/tenant-a/a/b.bin", Ct));
        Assert.Equal([1, 2, 3], (await tenantA.GetAsync("a/b.bin", Ct))!.Content);
        Assert.Equal(["a/b.bin"], await tenantA.ListAsync("a/", Ct));
        Assert.Null(await tenantB.GetAsync("a/b.bin", Ct));
        Assert.Empty(await tenantB.ListAsync(null, Ct));
        Assert.False(await tenantB.ExistsAsync("a/b.bin", Ct));
    }

    [Fact]
    public async Task TheMarker_IsWrittenUnderTheBasePath_ForAFreshStore_AndIsNeverListed()
    {
        var raw = Raw;
        var verifier = new StorageLayoutVerifier([raw], Options(raw.ProviderName));

        var layout = await verifier.EnsureAsync(raw.ProviderName, Ct);

        Assert.Equal(BasePath, layout.BasePath);
        Assert.True(layout.TenantPrefix);
        Assert.True(await raw.ExistsAsync($"{BasePath}/{MarkerFileName}", Ct));
        var visible = Layered("tenant-a", Options(raw.ProviderName));
        Assert.Empty(await visible.ListAsync(null, Ct));
        var state = Assert.Single(await verifier.DescribeAsync(Ct));
        Assert.Equal("verified", state.State);
    }

    [Fact]
    public async Task AMarkerThatDisagreesWithTheConfiguration_IsRefusedWithTheRestoreText()
    {
        var raw = Raw;
        await new StorageLayoutVerifier([raw], Options(raw.ProviderName, tenantPrefix: "true")).EnsureAsync(raw.ProviderName, Ct);

        var disagreeing = new StorageLayoutVerifier([raw], Options(raw.ProviderName, tenantPrefix: "false"));
        var ex = await Assert.ThrowsAsync<StorageLayoutException>(() => disagreeing.EnsureAsync(raw.ProviderName, Ct));

        Assert.Contains("Objects are not moved by Lari", ex.Message);
        Assert.Equal("mismatch", (await disagreeing.DescribeAsync(raw.ProviderName, Ct)).State);
    }

    [Fact]
    public async Task ExistingObjectsOutsideTheLayout_RefuseTheStart_NamingTheFirstKey()
    {
        var raw = Raw;
        await raw.PutAsync(Obj("whatsapp/inbox/1", 9), Ct);

        var verifier = new StorageLayoutVerifier([raw], Options(raw.ProviderName, basePath: null));
        var ex = await Assert.ThrowsAsync<StorageLayoutException>(() => verifier.EnsureAsync(raw.ProviderName, Ct));

        Assert.Contains("whatsapp/inbox/1", ex.Message);
        Assert.False(await raw.ExistsAsync(MarkerFileName, Ct), "a refusal must not write the marker");
    }

    [Fact]
    public async Task FindAnyObjectKey_IsNullForAnEmptyStore_AndHonoursTheExcludedKey()
    {
        var raw = Raw;
        Assert.Null(await raw.FindAnyObjectKeyAsync(null, Ct));

        await raw.PutAsync(Obj(MarkerFileName, 1), Ct);
        Assert.Null(await raw.FindAnyObjectKeyAsync(MarkerFileName, Ct));
        Assert.Equal(MarkerFileName, await raw.FindAnyObjectKeyAsync(null, Ct));

        await raw.PutAsync(Obj("deep/er/x.bin", 2), Ct);
        Assert.Equal("deep/er/x.bin", await raw.FindAnyObjectKeyAsync(MarkerFileName, Ct));
    }

    [Fact]
    public async Task FindAnyObjectKey_ThroughTheDecorator_NeverSeesTheMarkerOrAnotherTenant()
    {
        var raw = Raw;
        var options = Options(raw.ProviderName);
        await new StorageLayoutVerifier([raw], options).EnsureAsync(raw.ProviderName, Ct);
        var tenantA = Layered("tenant-a", options);
        var tenantB = Layered("tenant-b", options);

        Assert.Null(await tenantA.FindAnyObjectKeyAsync(null, Ct));
        await tenantA.PutAsync(Obj("x/y.bin", 4), Ct);

        Assert.Equal("x/y.bin", await tenantA.FindAnyObjectKeyAsync(null, Ct));
        Assert.Null(await tenantB.FindAnyObjectKeyAsync(null, Ct));
    }
}

/// <summary>The layout cases on the local provider (no emulator needed).</summary>
public sealed class LocalStorageLayoutProviderTests : StorageLayoutProviderTests
{
    private string? _root;

    protected override Task<IObjectStorage?> CreateRawAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"lari-layout-it-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        return Task.FromResult<IObjectStorage?>(new LocalFileObjectStorage(Options.Create(new LocalStorageOptions { RootPath = _root })));
    }

    protected override ValueTask DisposeRawAsync()
    {
        if (_root is not null && Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
            }
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>The layout cases on S3 (s3mock or another S3-compatible endpoint), including the signed URL.</summary>
public sealed class S3StorageLayoutProviderTests : StorageLayoutProviderTests
{
    private IAmazonS3? _client;
    private string? _bucket;

    protected override async Task<IObjectStorage?> CreateRawAsync()
    {
        var client = await StorageIntegrationInfrastructure.TryConnectS3Async();
        if (client is null)
        {
            return null;
        }

        _client = client;
        _bucket = $"lari-it-{Guid.NewGuid():N}";
        await client.PutBucketAsync(_bucket);
        return new S3ObjectStorage(new AwsS3StorageOptions
        {
            Bucket = _bucket,
            ServiceUrl = StorageIntegrationInfrastructure.S3Endpoint,
            ForcePathStyle = true,
            AccessKeyId = StorageIntegrationInfrastructure.S3AccessKey,
            SecretAccessKey = StorageIntegrationInfrastructure.S3SecretKey,
        });
    }

    [Fact]
    public async Task TheSignedUrl_ContainsTheBasePathAndTheTenantSegment_AndTheEmulatorAcceptsIt()
    {
        var raw = Raw;
        var options = StorageLayoutOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Modules:storage:aws-s3:BasePath"] = "lari/prod" }).Build());
        var registry = new StorageProviderRegistry([raw], options);
        var tenant = new PrefixedObjectStorage(registry.TryGet(raw.ProviderName)!, StorageTenantSegment.For("tenant-a"));
        await tenant.PutAsync(Obj("media/photo.bin", 7, 8, 9), Ct);

        var url = await tenant.TryGetPublicUrlAsync("media/photo.bin", TimeSpan.FromMinutes(5), Ct);

        Assert.NotNull(url);
        Assert.Contains("lari/prod/tenant-a/media/photo.bin", Uri.UnescapeDataString(new Uri(url).AbsolutePath));
        using var http = new HttpClient();
        var response = await http.GetAsync(url, Ct);
        Assert.True(response.IsSuccessStatusCode, $"the emulator refused the signed URL ({(int)response.StatusCode})");
        Assert.Equal([7, 8, 9], await response.Content.ReadAsByteArrayAsync(Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override async ValueTask DisposeRawAsync()
    {
        if (_client is null || _bucket is null)
        {
            return;
        }

        try
        {
            var listing = await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket });
            foreach (var obj in listing.S3Objects)
            {
                await _client.DeleteObjectAsync(_bucket, obj.Key);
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
    }
}

/// <summary>The layout cases on Azure Blob Storage or Azurite.</summary>
public sealed class AzureBlobStorageLayoutProviderTests : StorageLayoutProviderTests
{
    private BlobServiceClient? _service;
    private string? _containerName;

    protected override async Task<IObjectStorage?> CreateRawAsync()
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

    protected override async ValueTask DisposeRawAsync()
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

/// <summary>The layout cases on GCS or fake-gcs-server.</summary>
public sealed class GcsStorageLayoutProviderTests : StorageLayoutProviderTests
{
    private string? _priorEmulatorHost;
    private StorageClient? _client;
    private string? _bucket;

    protected override async Task<IObjectStorage?> CreateRawAsync()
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
        var options = new GcsStorageOptions { Bucket = _bucket, ProjectId = "lari-test-project" };
        var client = GcsObjectStorage.CreateClient(options);
        await client.CreateBucketAsync("lari-test-project", _bucket);
        _client = client;
        return new GcsObjectStorage(options);
    }

    protected override async ValueTask DisposeRawAsync()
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
