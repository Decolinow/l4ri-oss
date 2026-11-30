using System.Text.Json.Serialization;

namespace Lari.AI.Storage.Local.Infrastructure;

/// <summary>
/// JSON sidecar (<c>&lt;key&gt;.lari.json</c>) written next to each stored
/// object to round-trip <c>FileName</c> and <c>ContentType</c> metadata.
/// Opaque to consumers.
/// </summary>
internal sealed record LocalStorageSidecar(
    [property: JsonPropertyName("fileName")] string? FileName,
    [property: JsonPropertyName("contentType")] string ContentType);
