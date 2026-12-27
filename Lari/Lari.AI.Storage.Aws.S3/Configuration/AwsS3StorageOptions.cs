namespace Lari.AI.Storage.Aws.S3.Configuration;

/// <summary>
/// Configuration for the Amazon S3 storage provider (<c>aws-s3</c>), bound
/// from <c>Modules:storage:aws-s3:*</c> with <c>STORAGE_AWS_S3_*</c> env
/// fallbacks.
/// </summary>
public sealed class AwsS3StorageOptions
{
    /// <summary>Bucket that stores all objects. Required.</summary>
    public string Bucket { get; set; } = string.Empty;

    /// <summary>
    /// AWS region name (e.g. <c>us-east-1</c>). Ignored when
    /// <see cref="ServiceUrl"/> is set (custom/emulator endpoints carry their
    /// own addressing).
    /// </summary>
    public string? Region { get; set; }

    /// <summary>
    /// AWS access key id. When both <see cref="AccessKeyId"/> and
    /// <see cref="SecretAccessKey"/> are set they are used directly; when
    /// neither is set the AWS default credential chain applies (env, profile,
    /// or instance role). Setting exactly one is invalid.
    /// </summary>
    public string? AccessKeyId { get; set; }

    /// <summary>AWS secret access key — see <see cref="AccessKeyId"/>.</summary>
    public string? SecretAccessKey { get; set; }

    /// <summary>
    /// Custom S3-compatible endpoint (e.g. MinIO for development/tests).
    /// When set, <see cref="ForcePathStyle"/> is typically enabled too.
    /// </summary>
    public string? ServiceUrl { get; set; }

    /// <summary>
    /// Use path-style addressing (<c>{endpoint}/{bucket}/{key}</c>) instead of
    /// virtual-hosted addressing. Required for S3-compatible emulators.
    /// </summary>
    public bool ForcePathStyle { get; set; }

    /// <summary>
    /// Largest object, in bytes, that <c>GetAsync</c> reads into memory in one piece (default 256 MiB). A larger object is
    /// refused there with an <see cref="InvalidOperationException"/>; <c>OpenReadAsync</c> streams any size.
    /// </summary>
    public long MaxBufferedReadBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>
    /// Most keys one <c>ListAsync</c> call returns (default 1,000,000). A listing that would be longer fails with an
    /// <see cref="InvalidOperationException"/> instead of returning part of it.
    /// </summary>
    public int MaxListedKeys { get; set; } = 1_000_000;
}
