namespace Lari.AI.Core.Documents.Domain;

/// <summary>No parser reads files of this type. The message is written for the person who sent the file.</summary>
public sealed class UnsupportedDocumentTypeException(string extension)
    : NotSupportedException($"Files of type '{extension}' cannot be read. Send a PDF, Word (.docx), Excel, text, Markdown or HTML file.")
{
    /// <summary>The extension of the refused file, with its leading dot; empty when the name has none.</summary>
    public string Extension { get; } = extension;
}
