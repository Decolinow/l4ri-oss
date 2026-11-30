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
}
