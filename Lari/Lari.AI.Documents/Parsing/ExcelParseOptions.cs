namespace Lari.AI.Documents;

/// <summary>
/// Choices of the workbook reader where two behaviours are both reasonable. Every default indexes what a reader sees when
/// the workbook is opened; nothing that was deliberately hidden or only annotated is indexed unless it is asked for.
/// </summary>
public sealed record ExcelParseOptions
{
    /// <summary>
    /// Also read worksheets that are hidden or "very hidden". Default <c>false</c>: a hidden worksheet is usually
    /// scratch data, lookup lists or calculations that feed the visible sheets, and indexing it fills the index with rows
    /// that nobody sees. A hidden worksheet keeps its number, so the page of a chunk is still the position in the workbook.
    /// </summary>
    public bool IncludeHiddenSheets { get; init; }

    /// <summary>
    /// Read cell comments (notes and the text of threaded comments) of <c>.xlsx</c> workbooks: one list under each
    /// worksheet with the cell, its header and value, the text and the author. Default <c>false</c>: comments are
    /// working notes of the reviewers, not data of the worksheet.
    /// </summary>
    public bool IncludeComments { get; init; }

    /// <summary>
    /// Most rows read from one worksheet; the rest of the sheet is left out and a note says so. Default 100000. A value
    /// below 1 turns the limit off.
    /// </summary>
    public int MaxRowsPerSheet { get; init; } = 100_000;

    /// <summary>
    /// Most cells read from one worksheet (rows times columns); the rest of the sheet is left out and a note says so.
    /// Default 2000000. A value below 1 turns the limit off.
    /// </summary>
    public long MaxCellsPerSheet { get; init; } = 2_000_000;
}
