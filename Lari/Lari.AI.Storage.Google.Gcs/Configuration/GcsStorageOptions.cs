namespace Lari.AI.Storage.Google.Gcs.Configuration;

/// <summary>
/// Configuration for the Google Cloud Storage provider (<c>gcp-gcs</c>), bound
/// from <c>Modules:storage:gcp-gcs:*</c> with <c>STORAGE_GCP_GCS_*</c> env
/// fallbacks.
/// </summary>
public sealed class GcsStorageOptions
{
    /// <summary>Bucket that stores all objects. Required.</summary>
    public string Bucket { get; set; } = string.Empty;

    /// <summary>
    /// GCP project id (informational for bucket-scoped operations; the
    /// <c>fake-gcs-server</c> emulator accepts any value).
    /// </summary>
    public string? ProjectId { get; set; }

    /// <summary>
    /// Path to a service-account JSON credential file. When unset the SDK's
    /// Application Default Credentials apply; the SDK-native
    /// <c>STORAGE_EMULATOR_HOST</c> environment variable (for
    /// <c>fake-gcs-server</c>) takes precedence over both.
    /// </summary>
    public string? JsonCredentialsPath { get; set; }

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
