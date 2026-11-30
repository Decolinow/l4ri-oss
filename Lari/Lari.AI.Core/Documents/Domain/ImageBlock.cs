namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// An image.
/// </summary>
/// <param name="Name">Image name.</param>
/// <param name="ContentType">Media type.</param>
/// <param name="DataBase64">The image, Base64-encoded.</param>
public sealed record ImageBlock(string Name, string ContentType, string DataBase64) : Block;
