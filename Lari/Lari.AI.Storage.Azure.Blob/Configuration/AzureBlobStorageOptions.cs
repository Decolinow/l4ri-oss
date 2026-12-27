namespace Lari.AI.Storage.Azure.Blob.Configuration;

/// <summary>
/// Configuration for the Azure Blob storage provider (<c>azure-blob</c>), bound
/// from <c>Modules:storage:azure-blob:*</c> with <c>STORAGE_AZURE_BLOB_*</c>
/// env fallbacks.
/// </summary>
public sealed class AzureBlobStorageOptions
{
    /// <summary>Blob container that stores all objects. Required.</summary>
    public string Container { get; set; } = string.Empty;

    /// <summary>
    /// Azure Storage connection string (covers Azurite development-storage
    /// strings). Declared secret.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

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
