namespace Lari.AI.Storage.Domain;

/// <summary>
/// What a storage provider knows about an object without reading its content: the key, content type, size and
/// original file name. Returned by <c>IObjectStorage.GetInfoAsync</c>.
/// </summary>
public sealed record StoredObjectInfo(string Key, string ContentType, long SizeBytes, string? FileName = null);
