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
}
