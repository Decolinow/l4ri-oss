using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Tests.Fixtures;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.DocxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>Word tables: merged cells, multi-paragraph cells and nested tables.</summary>
public sealed class DocxTableTests
{
    private static async Task<TableBlock> TableOf(string bodyXml)
    {
        var model = await ModelOf(Build(bodyXml));
        return Assert.Single(model.Blocks.OfType<TableBlock>());
    }

    [Fact]
    public async Task PlainTable_IsUnchanged()
    {
        var table = await TableOf(Table(Row(Cell("Zone"), Cell("Total")), Row(Cell("ZN-047"), Cell("73,918.55"))));

        Assert.Equal(["Zone", "Total"], table.Headers);
        Assert.Equal(["ZN-047", "73,918.55"], Assert.Single(table.Rows));
    }

    [Fact]
    public async Task HorizontallyMergedHeader_PadsTheColumnsSoValuesStayUnderTheirHeaders()
    {
        var table = await TableOf(Table(
            Row(Cell("Region"), Cell("Revenue by quarter", span: 3), Cell("Total")),
            Row(Cell(""), Cell("Q1"), Cell("Q2"), Cell("Q3"), Cell("")),
            Row(Cell("Recife"), Cell("1,204.10"), Cell("2,985.30"), Cell("5,129.00"), Cell("9,318.40"))));

        Assert.Equal(["Region", "Revenue by quarter", "", "", "Total"], table.Headers);
        Assert.All(table.Rows, row => Assert.Equal(5, row.Count));
        Assert.Equal(["Recife", "1,204.10", "2,985.30", "5,129.00", "9,318.40"], table.Rows[1]);
    }

    [Fact]
    public async Task AGridSpanOfMillionsOfColumnsIsCappedToTheMaximumTableWidth()
    {
        var table = await TableOf(Table(
            Row(Cell("Wide", span: 2_000_000_000), Cell("After")),
            Row(Cell("a"), Cell("b"))));

        Assert.Equal(256, table.Headers.Count);
        Assert.Equal("Wide", table.Headers[0]);
    }

    [Fact]
    public async Task VerticallyMergedCells_RepeatTheValueOfTheCellThatOpenedTheMerge()
    {
        var table = await TableOf(Table(
            Row(Cell("Region"), Cell("Quarter"), Cell("Revenue")),
            Row(Cell("North", vMerge: "restart"), Cell("Q1"), Cell("100")),
            Row(Cell("", vMerge: "continue"), Cell("Q2"), Cell("200")),
            Row(Cell("", vMerge: "continue"), Cell("Q3"), Cell("300")),
            Row(Cell("South", vMerge: "restart"), Cell("Q1"), Cell("400")),
            Row(Cell("", vMerge: "continue"), Cell("Q2"), Cell("500")),
            Row(Cell("Total"), Cell("all"), Cell("1500"))));

        Assert.Equal(
            [["North", "Q1", "100"], ["North", "Q2", "200"], ["North", "Q3", "300"], ["South", "Q1", "400"], ["South", "Q2", "500"], ["Total", "all", "1500"]],
            table.Rows.Select(r => r.ToArray()).ToArray());
    }

    [Fact]
    public async Task MergeInTheHeaderOfARealTable_GivesWholeRows()
    {
        var text = await TextOf(Build(Table(
            Row(Cell("Region", vMerge: "restart"), Cell("Revenue by quarter (EUR)", span: 3), Cell("Total", vMerge: "restart")),
            Row(Cell("", vMerge: "continue"), Cell("Q1"), Cell("Q2"), Cell("Q3"), Cell("", vMerge: "continue")),
            Row(Cell("Recife"), Cell("1,204.10"), Cell("2,985.30"), Cell("5,129.00"), Cell("9,318.40")))));

        Assert.Contains("| Region | Revenue by quarter (EUR) |  |  | Total |", text);
        Assert.Contains("| Region | Q1 | Q2 | Q3 | Total |", text);
        Assert.Contains("| Recife | 1,204.10 | 2,985.30 | 5,129.00 | 9,318.40 |", text);
    }

    [Fact]
    public async Task CellWithSeveralParagraphsAndABreak_IsOneLineWithSeparatedWords()
    {
        var cell = CellXml(P("First paragraph.") + P("Second paragraph.") + PX("<w:r><w:t>line a</w:t><w:br/><w:t>line b</w:t></w:r>"));
        var table = await TableOf(Table(Row(Cell("Notes"), Cell("Code")), Row(cell, Cell("A|B"))));

        Assert.Equal("First paragraph. Second paragraph. line a line b", table.Rows[0][0]);
        Assert.Equal("A\\|B", table.Rows[0][1]);
    }

    [Fact]
    public async Task NestedTable_StaysInItsCellAsAMarkedLine()
    {
        var nested = Table(Row(Cell("Part"), Cell("Qty")), Row(Cell("Bolt"), Cell("12")));
        var cell = CellXml(P("Parts list:") + nested);
        var table = await TableOf(Table(Row(Cell("Item"), Cell("Details")), Row(Cell("Kit K-9"), cell)));

        Assert.Equal("Kit K-9", table.Rows[0][0]);
        Assert.Equal("Parts list: (nested table: Part / Qty; Bolt / 12)", table.Rows[0][1]);
    }

    [Fact]
    public async Task EmptyTable_YieldsAnEmptyTableBlock()
    {
        var model = await ModelOf(Build(P("Before.") + "<w:tbl><w:tblPr/></w:tbl>" + P("After.")));

        Assert.Contains(model.Blocks, b => b is TableBlock { Headers.Count: 0 });
    }

    [Fact]
    public async Task ContentControlInACell_IsRead()
    {
        var cell = CellXml("<w:sdt><w:sdtPr/><w:sdtContent>" + P("Controlled value CC-5") + "</w:sdtContent></w:sdt>");
        var table = await TableOf(Table(Row(Cell("Field")), Row(cell)));

        Assert.Equal("Controlled value CC-5", table.Rows[0][0]);
    }
}
