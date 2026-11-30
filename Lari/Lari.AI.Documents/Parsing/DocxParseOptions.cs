namespace Lari.AI.Documents;

/// <summary>
/// Choices of the Word reader where two behaviours are both reasonable. Every default keeps what a reader sees in Word
/// with the changes accepted and the review marks hidden; nothing a reader cannot see is indexed unless it is asked for.
/// </summary>
public sealed record DocxParseOptions
{
    /// <summary>
    /// Also render text that a tracked change deleted, wrapped in <c>~~strikethrough~~</c>. Default <c>false</c>: the text of
    /// a deletion is dropped, and the text of an insertion is always read.
    /// </summary>
    public bool IncludeTrackedDeletions { get; init; }

    /// <summary>
    /// Also read runs formatted as hidden text (the Word "Hidden" font effect). Default <c>false</c>: hidden text is not
    /// part of what the reader sees on screen or on paper.
    /// </summary>
    public bool IncludeHiddenText { get; init; }

    /// <summary>
    /// Read the review comments: a <c>[^c1]</c> marker where the comment is anchored and a "Comments" section after the body
    /// with the author, the date, the text and the text it was made on. Default <c>false</c>: comments are working notes of
    /// the reviewers, not content of the document, and they often name people or hold drafts that were never meant to be
    /// indexed.
    /// </summary>
    public bool IncludeComments { get; init; }

    /// <summary>
    /// Read the page headers and footers of the document, once each (identical text in several sections is kept once, page
    /// number fields are dropped), under a "Headers and footers" heading after the body. Default <c>true</c>: a letterhead
    /// or a footer often holds an address, a contract number or a confidentiality notice that nothing else in the file says.
    /// Footnotes and endnotes are always read.
    /// </summary>
    public bool IncludeHeadersAndFooters { get; init; } = true;
}
