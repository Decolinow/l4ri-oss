using DocumentFormat.OpenXml.Packaging;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Documents.Security;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace Lari.AI.Documents;

/// <summary>
/// Parser for PowerPoint <c>.pptx</c> files: the text of each slide in order (shapes and table cells), with its speaker notes, under a
/// <c>Slide N</c> heading whose page is the slide number. Hidden slides are left out. Slide images become attachments.
/// </summary>
public class PptxParser : IDocumentParser
{
    private const int MaxImages = 100;

    /// <inheritdoc/>
    public bool CanParse(string extension) => extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public async Task<DocumentContent> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
        => DocumentLocations.ToContent(await ParseStructuredAsync(stream, fileName, cancellationToken));

    /// <inheritdoc/>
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
        using var document = PresentationDocument.Open(stream, false);
        var presentation = document.PresentationPart;
        var blocks = new List<Block>();
        var attachments = new List<DocumentAttachment>();
        var seenImages = new HashSet<Uri>();
        var number = 0;

        foreach (var id in presentation?.Presentation?.SlideIdList?.Elements<P.SlideId>() ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            number++;
            if (id.RelationshipId?.Value is not { } relationship
                || presentation!.GetPartById(relationship) is not SlidePart slide
                || slide.Slide is null
                || slide.Slide.Show?.Value == false)
            {
                continue;
            }

            var location = new SourceSpan(number, 0, 0);
            var lines = Paragraphs(slide.Slide).ToList();
            var notes = slide.NotesSlidePart?.NotesSlide is { } notesSlide
                // The notes page also repeats the slide number as a field; only the body placeholder holds what the author wrote.
                ? notesSlide.Descendants<P.Shape>()
                    .Where(shape => shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value == P.PlaceholderValues.Body)
                    .SelectMany(Paragraphs)
                    .ToList()
                : [];
            if (lines.Count > 0 || notes.Count > 0)
            {
                blocks.Add(new HeadingBlock(2, $"Slide {number}") { Location = location });
                blocks.AddRange(lines.Select(line => new ParagraphBlock(line) { Location = location }));
                if (notes.Count > 0)
                {
                    blocks.Add(new ParagraphBlock("Notes: " + string.Join('\n', notes)) { Location = location });
                }
            }

            foreach (var image in slide.ImageParts)
            {
                if (attachments.Count >= MaxImages || !seenImages.Add(image.Uri))
                {
                    continue;
                }

                using var imageStream = image.GetStream();
                using var buffer = new MemoryStream();
                imageStream.CopyTo(buffer);
                attachments.Add(new DocumentAttachment(Path.GetFileName(image.Uri.ToString()), image.ContentType, Convert.ToBase64String(buffer.ToArray())));
            }
        }

        return new DocumentModel(DocumentLocations.Annotate(blocks), attachments);
    }

    private static IEnumerable<string> Paragraphs(DocumentFormat.OpenXml.OpenXmlElement element)
        => element.Descendants<A.Paragraph>()
            .Select(paragraph => string.Concat(paragraph.Descendants<A.Text>().Select(text => text.Text)).Trim())
            .Where(text => text.Length > 0);
}
