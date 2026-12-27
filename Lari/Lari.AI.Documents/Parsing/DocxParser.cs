using DocumentFormat.OpenXml.Packaging;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Documents.Security;

namespace Lari.AI.Documents;

/// <summary>
/// Parser for Word <c>.docx</c> files. The body becomes blocks (headings, paragraphs, tables, lists, code and quotes; comments, tracked deletions, hidden text and headers and footers as <see cref="DocxParseOptions"/> chooses),
/// embedded images become attachments, and the package properties (title, author, dates and so on) become metadata.
/// </summary>
public class DocxParser : IDocumentParser
{
    private readonly DocxParseOptions _options;

    /// <summary>Creates the parser.</summary>
    /// <param name="options">Reader options; <see langword="null"/> keeps the defaults.</param>
    public DocxParser(DocxParseOptions? options = null) => _options = options ?? new DocxParseOptions();

    /// <inheritdoc/>
    /// <remarks>True for <c>.docx</c>, compared case-insensitively.</remarks>
    public bool CanParse(string extension) => extension.Equals(".docx", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc/>
    /// <remarks>The text is the Markdown rendering of the blocks of <see cref="ParseStructuredAsync"/> (images are not part of the text and are returned as attachments), with the page spans when the blocks carry pages.</remarks>
    public async Task<DocumentContent> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        var model = await ParseStructuredAsync(stream, fileName, cancellationToken);
        return DocumentLocations.ToContent(model);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A stream that cannot seek is copied into memory first (as <see cref="ExcelParser"/> does). The archive is inflated and checked by <see cref="Lari.AI.Documents.Security.ZipBombGuard"/>, which refuses an archive that is too large,
    /// has too many entries or a suspicious compression ratio with <see cref="InvalidDataException"/>. The caller keeps ownership of the stream.
    /// A file without a main document part gives an empty model; a document without a body gives only the image attachments. Each block carries its character range in the rendered text.
    /// </remarks>
    public async Task<DocumentModel> ParseStructuredAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        if (!stream.CanSeek)
        {
            var buffered = new MemoryStream();
            await stream.CopyToAsync(buffered, cancellationToken);
            buffered.Position = 0;
            stream = buffered;
        }

        ZipBombGuard.Validate(stream, ZipBombLimits.Default, cancellationToken);
        using var wordDoc = WordprocessingDocument.Open(stream, false);
        var mainPart = wordDoc.MainDocumentPart;
        if (mainPart == null) return new DocumentModel([]);

        var attachments = new List<DocumentAttachment>();

        ExtractDocumentImages(mainPart, attachments);

        if (mainPart.Document?.Body is null)
        {
            return new DocumentModel([], attachments);
        }

        var blocks = new DocxReader(mainPart, _options, cancellationToken).Read();
        return new DocumentModel(DocumentLocations.Annotate(blocks), attachments, ReadProperties(wordDoc));
    }

    /// <summary>
    /// The document properties Word keeps in the package (File, Info): <c>title</c>, <c>author</c>, <c>subject</c>,
    /// <c>keywords</c>, <c>description</c>, <c>lastModifiedBy</c>, <c>category</c>, <c>created</c> and <c>modified</c> (UTC,
    /// ISO 8601). Only the properties that are set are returned; <c>null</c> when none is.
    /// </summary>
    private static Dictionary<string, object>? ReadProperties(WordprocessingDocument document)
    {
        var properties = document.PackageProperties;
        var metadata = new Dictionary<string, object>();

        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                metadata[key] = value.Trim();
            }
        }

        Add("title", properties.Title);
        Add("author", properties.Creator);
        Add("subject", properties.Subject);
        Add("keywords", properties.Keywords);
        Add("description", properties.Description);
        Add("lastModifiedBy", properties.LastModifiedBy);
        Add("category", properties.Category);
        Add("created", properties.Created?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        Add("modified", properties.Modified?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));

        return metadata.Count == 0 ? null : metadata;
    }

    private static void ExtractDocumentImages(MainDocumentPart mainPart, List<DocumentAttachment> attachments)
    {
        foreach (var imagePart in mainPart.ImageParts)
        {
            using var imageStream = imagePart.GetStream();
            using var ms = new MemoryStream();
            imageStream.CopyTo(ms);
            var base64 = Convert.ToBase64String(ms.ToArray());
            var name = Path.GetFileName(imagePart.Uri.ToString());
            attachments.Add(new DocumentAttachment(name, imagePart.ContentType, base64));
        }
    }
}
