namespace Lari.AI.Documents;

/// <summary>
/// Choices of the PDF reader where two behaviours are both reasonable. The defaults keep every line of the page text, as
/// the reader always did; the options remove or add content on request.
/// </summary>
public sealed record PdfParseOptions
{
    /// <summary>
    /// Drop the lines that repeat at the top or the bottom of most pages (running headers, footers, "Page 3 of 12"), compared
    /// with digits ignored. It needs at least three pages and looks at the first two and the last two lines of each page;
    /// a line is dropped when it repeats on at least 60 percent of the pages. Default <c>false</c>: the text of a PDF is kept
    /// as it is, because a running header is sometimes the only place that names the document or the chapter.
    /// </summary>
    public bool RemoveRepeatedHeadersAndFooters { get; init; }

    /// <summary>
    /// Read the text of annotations that carry a comment (sticky notes, text markup comments, free text) under an
    /// "Annotations" heading after the pages, with the page number. Default <c>false</c>: annotations are review notes, not
    /// content of the document. Link annotations and form fields are not affected: links always become <c>[text](url)</c> and
    /// filled form fields are always read.
    /// </summary>
    public bool IncludeAnnotations { get; init; }

    /// <summary>
    /// Pages that are read; the text says when the document has more. Default 2000. A value below 1 turns the limit off.
    /// </summary>
    public int MaxPages { get; init; } = 2_000;

    /// <summary>
    /// Images that are kept as attachments; the text says when some are left out. Default 200. A value below 1 turns the limit off.
    /// </summary>
    public int MaxImages { get; init; } = 200;

    /// <summary>
    /// Bytes of all the kept images together, before base64. An image with more pixels than this number is not decoded either.
    /// Default 67108864 (64 MiB). A value below 1 turns the limit off.
    /// </summary>
    public long MaxImageBytes { get; init; } = 64 * 1024 * 1024;
}
