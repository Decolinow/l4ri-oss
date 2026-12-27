using Lari.AI.Core.Documents.Domain;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.XlsxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>The size of a worksheet and of a merged range come from the file, so they are capped before anything loops over them.</summary>
public sealed class ExcelParserLimitsTests
{
    [Fact]
    public async Task AMergedRangeOverTheWholeSheetIsClampedToTheCellsThatWereRead()
    {
        var sheet = new Sheet
        {
            Name = "Banner",
            Rows = [["Title", "B", "C"], ["x", "y", "z"]],
            Merges = ["A1:XFD1048576"]
        };

        var model = await ModelOf(Build([sheet]));

        var table = model.Blocks.OfType<TableBlock>().Single();
        Assert.Equal("Title", table.Headers[0]);
        Assert.Equal("Title", table.Rows[0][0]);
    }

    [Fact]
    public async Task AWorksheetOverTheRowLimitIsCutAndSaysSo()
    {
        var rows = new List<object?[]> { new object?[] { "Item", "Qty" } };
        rows.AddRange(Enumerable.Range(1, 30).Select(i => new object?[] { $"item-{i}", i }));
        var model = await ModelOf(Build([new Sheet { Name = "Big", Rows = rows.ToArray() }]), new ExcelParseOptions { MaxRowsPerSheet = 10 });

        var table = model.Blocks.OfType<TableBlock>().Single();
        Assert.Equal(9, table.Rows.Count);
        Assert.Contains(model.Blocks.OfType<ParagraphBlock>(), p => p.Text.Contains("truncated", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AWorksheetOverTheCellLimitIsCutAndALimitOfZeroTurnsItOff()
    {
        var rows = Enumerable.Range(0, 20).Select(i => new object?[] { $"a{i}", $"b{i}", $"c{i}", $"d{i}" }).ToArray();
        var book = Build([new Sheet { Name = "Wide", Rows = rows }]);

        var cut = await ModelOf(book, new ExcelParseOptions { MaxCellsPerSheet = 20 });
        var all = await ModelOf(book, new ExcelParseOptions { MaxCellsPerSheet = 0, MaxRowsPerSheet = 0 });

        Assert.Equal(4, cut.Blocks.OfType<TableBlock>().Single().Rows.Count);
        Assert.Equal(19, all.Blocks.OfType<TableBlock>().Single().Rows.Count);
        Assert.DoesNotContain(all.Blocks.OfType<ParagraphBlock>(), p => p.Text.Contains("truncated", StringComparison.OrdinalIgnoreCase));
    }
}
