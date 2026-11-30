using Amazon.S3;
using Amazon.S3.Model;
using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.ContractTests;

namespace Lari.AI.Storage.Integration.Tests;

/// <summary>Runs the shared storage contract against an S3-compatible endpoint.</summary>
public sealed class S3ObjectStorageIntegrationTests : ObjectStorageContractTests
{
    private IAmazonS3? _client;
    private string? _bucket;

    protected override async Task<IObjectStorage?> CreateStorageAsync()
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

    protected override async ValueTask DisposeStorageAsync()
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
