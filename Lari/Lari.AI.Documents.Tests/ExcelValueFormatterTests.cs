using System.Globalization;
using Xunit;

namespace Lari.AI.Documents.Tests;

/// <summary>Cell values rendered as the cell shows them, independent of the culture of the host.</summary>
public sealed class ExcelValueFormatterTests
{
    private static readonly DateTime Date = new(2026, 5, 2, 0, 0, 0, DateTimeKind.Unspecified);
    private static readonly DateTime DateTimeValue = new(2026, 5, 2, 14, 5, 9);

    [Theory]
    [InlineData("dd/mm/yyyy", "02/05/2026")]
    [InlineData("mm/dd/yyyy", "05/02/2026")]
    [InlineData("yyyy-mm-dd", "2026-05-02")]
    [InlineData("d mmm yyyy", "2 May 2026")]
    [InlineData("dddd, mmmm d, yyyy", "Saturday, May 2, 2026")]
    [InlineData("yy", "26")]
    [InlineData("[$-409]d-mmm-yy;@", "2-May-26")]
    [InlineData("dd\"/\"mm", "02/05")]
    public void Dates_FollowTheFormatOfTheCell(string format, string expected)
        => Assert.Equal(expected, ExcelValueFormatter.Format(Date, format));

    [Theory]
    [InlineData("hh:mm:ss", "14:05:09")]
    [InlineData("h:mm AM/PM", "2:05 PM")]
    [InlineData("yyyy-mm-dd hh:mm", "2026-05-02 14:05")]
    [InlineData("m/d/yyyy h:mm", "5/2/2026 14:05")]
    public void MinutesAndMonthsAreToldApartByTheirNeighbours(string format, string expected)
        => Assert.Equal(expected, ExcelValueFormatter.Format(DateTimeValue, format));

    [Fact]
    public void ADateWithoutAFormat_IsIso()
    {
        Assert.Equal("2026-05-02", ExcelValueFormatter.Format(Date, null));
        Assert.Equal("2026-05-02 14:05:09", ExcelValueFormatter.Format(DateTimeValue, null));
        Assert.Equal("2026-05-02", ExcelValueFormatter.Format(Date, "General"));
    }

    [Theory]
    [InlineData(3.14159, "0.00", "3.14")]
    [InlineData(2.5, "0", "3")]
    [InlineData(1234567.891, "#,##0.00", "1,234,567.89")]
    [InlineData(1234567.891, "#,##0", "1,234,568")]
    [InlineData(0.15, "0%", "15%")]
    [InlineData(0.1234, "0.0%", "12.3%")]
    [InlineData(1234.5, "$#,##0.00", "$1,234.50")]
    [InlineData(-1234.5, "$#,##0.00", "-$1,234.50")]
    [InlineData(-1234.5, "#,##0.00;(#,##0.00)", "(1,234.50)")]
    [InlineData(1234.5, "[$€-407] #,##0.00", "€ 1,234.50")]
    [InlineData(1234.5, "#,##0.00\" EUR\"", "1,234.50 EUR")]
    [InlineData(7, "000", "007")]
    [InlineData(0.5, "#.00", ".50")]
    [InlineData(1.5, "0.##", "1.5")]
    [InlineData(2, "0.##", "2")]
    [InlineData(12345.678, "0.00E+00", "1.23E+04")]
    [InlineData(-0.001, "0.00", "0.00")]
    [InlineData(1234.5678, "General", "1234.5678")]
    [InlineData(1234.5678, null, "1234.5678")]
    [InlineData(1234.5678, "@", "1234.5678")]
    public void Numbers_FollowTheFormatOfTheCell(double value, string? format, string expected)
        => Assert.Equal(expected, ExcelValueFormatter.Format(value, format));

    [Fact]
    public void GeneralNumbers_ShowFifteenSignificantDigits_NotTheFloatingPointNoise()
    {
        Assert.Equal("0.3", ExcelValueFormatter.Format(0.1 + 0.2, null));
        Assert.Equal("3", ExcelValueFormatter.Format(3.0, null));
        Assert.Equal("1E+20", ExcelValueFormatter.Format(1e20, null));
    }

    [Fact]
    public void AnUnknownFormat_FallsBackToThePlainValue()
    {
        Assert.Equal("1.5", ExcelValueFormatter.Format(1.5, "# ?/?"));
        Assert.Equal("1.5", ExcelValueFormatter.Format(1.5, "R$ 0.00;;"));
    }

    [Fact]
    public void ValuesOfOtherKinds()
    {
        Assert.Equal("", ExcelValueFormatter.Format(null, "0.00"));
        Assert.Equal("text", ExcelValueFormatter.Format("text", "0.00"));
        Assert.Equal("TRUE", ExcelValueFormatter.Format(true, null));
        Assert.Equal("FALSE", ExcelValueFormatter.Format(false, null));
        Assert.Equal("42", ExcelValueFormatter.Format(42, null));
        Assert.Equal("26:30:15", ExcelValueFormatter.Format(new TimeSpan(1, 2, 30, 15), null));
        Assert.Equal("#DIV/0!", ExcelValueFormatter.Format(ExcelDataReader.CellError.DIV0, null));
    }

    [Theory]
    [InlineData("pt-BR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public void TheOutputDoesNotDependOnTheCultureOfTheHost(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            Assert.Equal("02/05/2026", ExcelValueFormatter.Format(Date, "dd/mm/yyyy"));
            Assert.Equal("2 May 2026", ExcelValueFormatter.Format(Date, "d mmm yyyy"));
            Assert.Equal("2026-05-02", ExcelValueFormatter.Format(Date, null));
            Assert.Equal("1,234.50", ExcelValueFormatter.Format(1234.5, "#,##0.00"));
            Assert.Equal("1234.5", ExcelValueFormatter.Format(1234.5, null));
            Assert.Equal("0.5", ExcelValueFormatter.Format(0.5, null));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
