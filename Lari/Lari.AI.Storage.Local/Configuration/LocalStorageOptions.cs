namespace Lari.AI.Storage.Local.Configuration;

/// <summary>
/// Configuration for the default in-disk storage provider (<c>storage-local</c>).
/// </summary>
public sealed class LocalStorageOptions
{
    /// <summary>
    /// Root directory under which all objects are stored. Keys map to safe
    /// relative paths under this root. Host default is
    /// <c>&lt;content root&gt;/data/storage</c>; env fallback
    /// <c>STORAGE_LOCAL_ROOT_PATH</c>.
    /// </summary>
    public string RootPath { get; set; } = "data/storage";
}
