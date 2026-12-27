namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// The original file a document was indexed from, when it was kept. It describes the file and holds no storage location: the
/// location is derived by the source file store from the tenant, collection, document and <paramref name="Revision"/>.
/// </summary>
/// <param name="Revision">Random id of this copy of the file; a replaced document gets a new one.</param>
/// <param name="FileName">Name of the uploaded file.</param>
/// <param name="ContentType">Media type declared by the upload.</param>
/// <param name="SizeBytes">Size of the file in bytes.</param>
public sealed record RagSourceFile(string Revision, string FileName, string ContentType, long SizeBytes);
