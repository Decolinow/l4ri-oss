using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Infrastructure;

/// <summary>
/// The small object <c>.lari-storage-layout.json</c> stored at <c>&lt;BasePath&gt;/</c> of a provider. It records
/// the layout the store was initialised with, so a later change of <c>BasePath</c> or <c>TenantPrefix</c> is
/// refused at start instead of silently hiding objects.
/// </summary>
public sealed record StorageLayoutMarker(
    [property: JsonPropertyName("schema")] int Schema,
    [property: JsonPropertyName("basePath")] string BasePath,
    [property: JsonPropertyName("tenantPrefix")] bool TenantPrefix)
{
    /// <summary>The object name of the marker (relative to the base path).</summary>
    public const string FileName = ".lari-storage-layout.json";

    /// <summary>Current version of the marker schema.</summary>
    public const int CurrentSchema = 1;

    /// <summary>The key of the marker in the raw provider for <paramref name="basePath"/>.</summary>
    public static string KeyFor(string basePath)
        => string.IsNullOrEmpty(basePath) ? FileName : $"{basePath}/{FileName}";

    /// <summary>Reads the marker through the raw provider; <c>null</c> when there is none.</summary>
    public static async Task<StorageLayoutMarker?> ReadAsync(IObjectStorage raw, string markerKey, CancellationToken cancellationToken)
    {
        var obj = await raw.GetAsync(markerKey, cancellationToken).ConfigureAwait(false);
        if (obj is null)
        {
            return null;
        }

        try
        {
            var marker = JsonSerializer.Deserialize<StorageLayoutMarker>(obj.Content);
            if (marker is null || marker.Schema != CurrentSchema || marker.BasePath is null)
            {
                throw new JsonException("unsupported content");
            }

            return marker;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Storage provider '{raw.ProviderName}' has an unreadable layout marker '{markerKey}' ({ex.Message}). " +
                "Delete the marker object to let Lari re-evaluate the store.");
        }
    }

    /// <summary>Writes the marker through the raw provider.</summary>
    public Task WriteAsync(IObjectStorage raw, string markerKey, CancellationToken cancellationToken)
    {
        var content = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this));
        return raw.PutAsync(
            new StoredObject(markerKey, content, "application/json", content.Length, FileName),
            cancellationToken);
    }
}
