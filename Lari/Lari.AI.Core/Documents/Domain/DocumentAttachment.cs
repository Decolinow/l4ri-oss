namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// A file embedded in a document.
/// </summary>
/// <param name="Name">File name.</param>
/// <param name="ContentType">Media type.</param>
/// <param name="DataBase64">The content, Base64-encoded.</param>
public record DocumentAttachment(string Name, string ContentType, string DataBase64);
