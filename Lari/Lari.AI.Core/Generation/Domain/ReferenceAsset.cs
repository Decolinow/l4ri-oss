namespace Lari.AI.Core.Generation.Domain;

/// <summary>
/// A stored asset passed into a generation request as conditioning input
/// (e.g. a brand character's reference image for image-to-image/character-
/// consistent generation). <see cref="StorageKey"/> refers to an object
/// already present in the tenant's configured <c>IObjectStorage</c> —
/// generation ports receive materialized content only at the provider boundary;
/// the aggregate and persisted asset still retain only the storage key.
/// </summary>
public sealed record ReferenceAsset(
    string StorageKey,
    string ContentType,
    string? Role = null,
    byte[]? Content = null)
{
    /// <summary>True when the asset carries its bytes.</summary>
    public bool IsMaterialized => Content is { Length: > 0 };
}
