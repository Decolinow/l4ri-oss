using Amazon.S3;
using Amazon.S3.Model;
using Amazon.Runtime;
using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.ContractTests;

namespace Lari.AI.Storage.Aws.S3.Tests.Infrastructure;

/// <summary>
/// Runs the shared <see cref="ObjectStorageContractTests"/> suite against the
/// S3 adapter. Backed by an S3-compatible emulator only when
/// <c>LARI_TEST_S3_ENDPOINT</c>, <c>LARI_TEST_S3_ACCESS_KEY</c> and
/// <c>LARI_TEST_S3_SECRET_KEY</c> are all set explicitly (there is no built-in
/// endpoint); the contract base skips every test when they are unset or the
/// emulator is unreachable, so the default suite has no network/credential
/// dependency.
/// </summary>
public sealed class AwsS3ObjectStorageContractTests : ObjectStorageContractTests
{
    private IAmazonS3? _client;
    private string? _bucket;

    protected override async Task<IObjectStorage?> CreateStorageAsync()
    {
        var endpoint = Env("LARI_TEST_S3_ENDPOINT");
        var accessKey = Env("LARI_TEST_S3_ACCESS_KEY");
        var secretKey = Env("LARI_TEST_S3_SECRET_KEY");
        if (endpoint is null || accessKey is null || secretKey is null)
        {
            return null;
        }

        var client = new AmazonS3Client(
            new BasicAWSCredentials(accessKey, secretKey),
            new AmazonS3Config
            {
                ServiceURL = endpoint,
                ForcePathStyle = true,
                MaxErrorRetry = 0,
                Timeout = TimeSpan.FromSeconds(5),
            });

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ListBucketsAsync(cts.Token);
        }
        catch
        {
            client.Dispose();
            return null;
        }

        _client = client;
        _bucket = $"lari-test-{Guid.NewGuid():N}";
        await client.PutBucketAsync(_bucket);

        return new S3ObjectStorage(new AwsS3StorageOptions
        {
            Bucket = _bucket,
            ServiceUrl = endpoint,
            ForcePathStyle = true,
            AccessKeyId = accessKey,
            SecretAccessKey = secretKey,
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

    protected override string UnavailableReason =>
        "Set LARI_TEST_S3_ENDPOINT, LARI_TEST_S3_ACCESS_KEY and LARI_TEST_S3_SECRET_KEY to run against an S3-compatible service.";

    private static string? Env(string name)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
