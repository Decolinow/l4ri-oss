using Lari.AI.Core.Documents.Ports;

namespace Lari.AI.Documents;

/// <summary>
/// Maps a file extension to a new parser instance: <c>.pdf</c> to <see cref="PdfParser"/>, <c>.docx</c> to <see cref="DocxParser"/>, <c>.xlsx</c> and <c>.xls</c> to
/// <see cref="ExcelParser"/>, and <c>.txt</c>, <c>.md</c> and <c>.markdown</c> to <see cref="TextParser"/> (extensions are matched case-insensitively). The reader
/// options given to the constructor are handed to every parser it creates. It does not look at the <see cref="IDocumentParser"/> services registered in the container.
/// </summary>
public class DocumentParserFactory
{
    private readonly Dictionary<string, Func<IDocumentParser>> _parsers;

    /// <param name="docxOptions">Options of the Word reader; <c>null</c> keeps the defaults.</param>
    /// <param name="excelOptions">Options of the workbook reader; <c>null</c> keeps the defaults.</param>
    /// <param name="pdfOptions">Options of the PDF reader; <c>null</c> keeps the defaults.</param>
    public DocumentParserFactory(DocxParseOptions? docxOptions = null, ExcelParseOptions? excelOptions = null, PdfParseOptions? pdfOptions = null)
    {
        _parsers = new Dictionary<string, Func<IDocumentParser>>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = () => new PdfParser(pdfOptions),
            [".docx"] = () => new DocxParser(docxOptions),
            [".xlsx"] = () => new ExcelParser(excelOptions),
            [".xls"] = () => new ExcelParser(excelOptions),
            [".txt"] = () => new TextParser(),
            [".md"] = () => new TextParser(),
            [".markdown"] = () => new TextParser(),
        };
    }

    /// <summary>Creates a parser for the extension. Virtual so a host or a test can substitute other parsers.</summary>
    /// <param name="extension">File extension including the leading dot, for example <c>.pdf</c>.</param>
    /// <returns>A new parser configured with the options of the factory.</returns>
    /// <exception cref="NotSupportedException">No parser is registered for the extension.</exception>
    public virtual IDocumentParser CreateParser(string extension)
    {
        if (_parsers.TryGetValue(extension, out var factory))
            return factory();
        throw new NotSupportedException($"No parser registered for extension '{extension}'.");
    }
}
