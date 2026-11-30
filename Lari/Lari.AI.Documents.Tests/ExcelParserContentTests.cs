using System.Globalization;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Tests.Fixtures;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.XlsxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>Worksheets, merged cells, number formats, comments, charts, names and images of a workbook.</summary>
public sealed class ExcelParserContentTests
{
    private static double Serial(DateTime date) => (date - new DateTime(1899, 12, 30)).TotalDays;

    private static Sheet Inventory() => new()
    {
        Name = "Inventory",
        Rows = [["Item", "Code", "Quantity"], ["Copper kettle", "KTL-7720", 14], ["Salt cellar", "SLT-1184", 220]]
    };

    [Fact]
    public async Task WorksheetBecomesAHeadingAndATable_BlankRowsAndEmptyColumnsAreDropped()
    {
        var sheet = new Sheet
        {
            Name = "Stock",
            Rows = [[], ["Item", "Qty", null], ["Bolt", 5, null], [], ["Nut", 7, null]]
        };

        var model = await ModelOf(Build([sheet]));

        Assert.Equal("Stock", model.Blocks.OfType<HeadingBlock>().Single().Text);
        var table = model.Blocks.OfType<TableBlock>().Single();
        Assert.Equal(["Item", "Qty"], table.Headers);
        Assert.Equal([["Bolt", "5"], ["Nut", "7"]], table.Rows.Select(r => r.ToArray()).ToArray());
    }

    [Fact]
    public async Task EmptyWorksheetIsSkipped_ButKeepsItsNumber()
    {
        var model = await ModelOf(Build([Inventory(), new Sheet { Name = "Empty" }, new Sheet { Name = "Last", Rows = [["A"], ["b"]] }]));

        Assert.Equal(["Inventory", "Last"], model.Blocks.OfType<HeadingBlock>().Select(h => h.Text));
        Assert.Equal(3, model.Blocks.OfType<HeadingBlock>().Last().Location!.Page);
    }

    [Fact]
    public async Task HiddenAndVeryHiddenWorksheets_AreSkippedByDefault_AndReadOnRequest()
    {
        var book = Build([
            Inventory(),
            new Sheet { Name = "Lookup", State = "hidden", Rows = [["Key", "Value"], ["K1", "HIDDEN-1"]] },
            new Sheet { Name = "Calc", State = "veryHidden", Rows = [["Step"], ["VERYHIDDEN-2"]] },
            new Sheet { Name = "Suppliers", Rows = [["Name"], ["Harbour Tinsmiths"]] }]);

        var byDefault = await ModelOf(book);
        var all = await ModelOf(book, new ExcelParseOptions { IncludeHiddenSheets = true });

        Assert.Equal(["Inventory", "Suppliers"], byDefault.Blocks.OfType<HeadingBlock>().Select(h => h.Text));
        Assert.Equal(4, byDefault.Blocks.OfType<HeadingBlock>().Last().Location!.Page);
        Assert.Equal(["Inventory", "Lookup", "Calc", "Suppliers"], all.Blocks.OfType<HeadingBlock>().Select(h => h.Text));
        Assert.Contains("HIDDEN-1", await TextOf(book, new ExcelParseOptions { IncludeHiddenSheets = true }));
        Assert.DoesNotContain("HIDDEN-1", await TextOf(book));
    }

    [Fact]
    public async Task Dates_NumbersAndBooleans_AreRenderedAsTheCellShowsThem_WhateverTheHostCulture()
    {
        var sheet = new Sheet
        {
            Name = "Ledger",
            Rows =
            [
                ["Date", "Amount", "Rate", "Paid", "Note"],
                [new Num(Serial(new DateTime(2026, 5, 2)), "dd/mm/yyyy"), new Num(1234.5, "#,##0.00"), new Num(0.075, "0.0%"), true, "ok"],
                [new Num(Serial(new DateTime(2026, 5, 3, 14, 30, 0)), "yyyy-mm-dd hh:mm"), 2.5, new Num(0.1 + 0.2), false, "late"]
            ]
        };
        var book = Build([sheet]);

        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
        string text;
        try
        {
            text = await TextOf(book);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        Assert.Contains("| 02/05/2026 | 1,234.50 | 7.5% | TRUE | ok |", text);
        Assert.Contains("| 2026-05-03 14:30 | 2.5 | 0.3 | FALSE | late |", text);
    }

    [Fact]
    public async Task MergedCells_RepeatDownTheFirstColumn_AndNotAcrossABanner_EvenBelowLeadingBlankRows()
    {
        var sheet = new Sheet
        {
            Name = "Sales",
            Rows =
            [
                [],
                [],
                ["Region", "Quarter", "Revenue"],
                ["North", "Q1", 100],
                [null, "Q2", 200],
                [null, "Q3", 300],
                ["South", "Q1", 400]
            ],
            Merges = ["A4:A6"]
        };

        var table = (await ModelOf(Build([sheet]))).Blocks.OfType<TableBlock>().Single();

        Assert.Equal(
            [["North", "Q1", "100"], ["North", "Q2", "200"], ["North", "Q3", "300"], ["South", "Q1", "400"]],
            table.Rows.Select(r => r.ToArray()).ToArray());
    }

    [Fact]
    public async Task AMergedBanner_IsOneValueNotOnePerColumn()
    {
        var sheet = new Sheet
        {
            Name = "Report",
            Rows = [["Quarterly figures", null, null], ["Region", "Q1", "Q2"], ["North", 1, 2]],
            Merges = ["A1:C1"]
        };

        var table = (await ModelOf(Build([sheet]))).Blocks.OfType<TableBlock>().Single();

        Assert.Equal(["Quarterly figures", "", ""], table.Headers);
        Assert.Equal(["Region", "Q1", "Q2"], table.Rows[0]);
    }

    [Fact]
    public async Task CellComments_AreOffByDefault_AndListedWithTheirCellContextWhenAsked()
    {
        var sheet = new Sheet
        {
            Name = "Inventory",
            Rows = [["Item", "Code", "Quantity"], ["Copper kettle", "KTL-7720", 14]],
            Comments = [("C2", "Ana Lima", "Counted twice, recount due CMT-5521."), ("A2", "tc={1234}", "[Threaded comment]\n\nYour version of Excel allows you to read this threaded comment.\n\nComment:\n    Check the supplier.")]
        };
        var book = Build([sheet]);

        var byDefault = await TextOf(book);
        var withComments = await TextOf(book, new ExcelParseOptions { IncludeComments = true });

        Assert.DoesNotContain("CMT-5521", byDefault);
        Assert.Contains("Cell comments:\n", withComments);
        Assert.Contains("- C2 (Quantity = 14): Counted twice, recount due CMT-5521. (Ana Lima)", withComments);
        Assert.Contains("- A2 (Item = Copper kettle): Check the supplier.\n", withComments);
    }

    [Fact]
    public async Task ChartTitlesSeriesAndAxes_AreReadUnderTheirWorksheet()
    {
        var sheet = new Sheet
        {
            Name = "Data",
            Rows = [["Quarter", "North", "South"], ["Q1", 1, 2]],
            ChartTitle = "Revenue by quarter",
            ChartSeries = ["North", "South"],
            ChartAxisTitle = "Quarter of 2026"
        };

        var model = await ModelOf(Build([sheet]));

        var chart = model.Blocks.OfType<ParagraphBlock>().Single();
        Assert.Equal("[Chart] Revenue by quarter - series: North, South - axes: Quarter of 2026", chart.Text);
        Assert.Equal(1, chart.Location!.Page);
    }

    [Fact]
    public async Task NamedRanges_AreListedOnceWithoutAPage_AndPrintAreasAreIgnored()
    {
        var book = Build(
            [Inventory(), new Sheet { Name = "Rates", Rows = [["Rate"], [0.23]] }],
            definedNames:
            [
                ("TaxRate", "Rates!$A$2", null),
                ("_xlnm.Print_Area", "Inventory!$A$1:$C$3", 0),
                ("LocalNote", "Inventory!$A$1", 0),
                ("Vat", "0.23", null)
            ]);

        var model = await ModelOf(book);
        var text = await TextOf(book);

        var names = model.Blocks.OfType<TableBlock>().Last();
        Assert.Equal(["Name", "Refers to", "Scope"], names.Headers);
        Assert.Equal(
            [["TaxRate", "Rates!$A$2", "workbook"], ["LocalNote", "Inventory!$A$1", "Inventory"], ["Vat", "0.23", "workbook"]],
            names.Rows.Select(r => r.ToArray()).ToArray());
        Assert.Null(model.Blocks.OfType<HeadingBlock>().Last().Location!.Page);
        Assert.DoesNotContain("Print_Area", text);
    }

    [Fact]
    public async Task EmbeddedImagesAreAttachments_AndPropertiesAreMetadata()
    {
        var sheet = new Sheet { Name = "Photos", Rows = [["Label"], ["Pier"]], WithImage = true };
        var core = DocxFixture.CoreProperties(title: "Pier survey", creator: "Rui");

        var model = await ModelOf(Build([sheet], coreProperties: core));

        var image = Assert.Single(model.Attachments!);
        Assert.Equal("image/png", image.ContentType);
        Assert.StartsWith("iVBOR", image.DataBase64);
        Assert.Equal("Pier survey", model.Metadata!["title"]);
        Assert.Equal("Rui", model.Metadata["author"]);
    }

    [Fact]
    public async Task APlainWorkbook_HasNoAttachmentsOrMetadata_AndKeepsItsSheetNumbers()
    {
        var model = await ModelOf(Build([Inventory()]));

        Assert.Null(model.Attachments);
        Assert.Null(model.Metadata);
        Assert.Equal(1, model.Blocks.OfType<TableBlock>().Single().Location!.Page);
    }

    [Fact]
    public async Task PipesAndLineBreaksInCells_DoNotBreakTheTable()
    {
        var sheet = new Sheet { Name = "T", Rows = [["A|B", "Note"], ["x", "line one\nline two"]] };

        var text = await TextOf(Build([sheet]));

        Assert.Contains("| A\\|B | Note |", text);
        Assert.Contains("| x | line one line two |", text);
    }

    [Fact]
    public async Task ABrokenWorkbookSupplement_DoesNotStopTheCellsFromBeingRead()
    {
        // A workbook whose comments part is not valid XML: the cells are still read.
        var good = Build([new Sheet { Name = "S", Rows = [["A"], ["v1"]], Comments = [("A2", "x", "y")] }]);
        var broken = Corrupt(good, "xl/comments1.xml");

        var text = await TextOf(broken, new ExcelParseOptions { IncludeComments = true });

        Assert.Contains("v1", text);
    }

    private static byte[] Corrupt(byte[] package, string entryName)
    {
        using var input = new MemoryStream(package);
        using var output = new MemoryStream();
        using (var source = new System.IO.Compression.ZipArchive(input, System.IO.Compression.ZipArchiveMode.Read))
        using (var target = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                var copy = target.CreateEntry(entry.FullName);
                using var write = copy.Open();
                if (entry.FullName == entryName)
                {
                    write.Write("<<<not xml"u8);
                }
                else
                {
                    using var read = entry.Open();
                    read.CopyTo(write);
                }
            }
        }

        return output.ToArray();
    }
}
