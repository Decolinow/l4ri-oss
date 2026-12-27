namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>The original file handed to ingestion, to be kept next to the indexed text.</summary>
/// <param name="OpenRead">Opens a new stream over the file; the caller of this delegate disposes it.</param>
/// <param name="SizeBytes">Size of the file in bytes.</param>
/// <param name="FileName">Name of the uploaded file.</param>
/// <param name="ContentType">Media type declared by the upload.</param>
public sealed record RagSourceUpload(Func<Stream> OpenRead, long SizeBytes, string FileName, string ContentType);
