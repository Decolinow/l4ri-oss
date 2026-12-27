using System.Text.Json;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalExportTests
{
    [Theory]
    [InlineData("Write to ana.souza+x@example.com now", "Write to [email] now")]
    [InlineData("Call +55 (11) 91234-5678 or 11 3456-7890", "Call [phone] or [phone]")]
    [InlineData("CPF 123.456.789-09 and 12345678909", "CPF [document] and [document]")]
    [InlineData("CNPJ 12.345.678/0001-95", "CNPJ [document]")]
    [InlineData("Card 4111 1111 1111 1111 ok", "Card [card] ok")]
    [InlineData("Token Bearer abcdef1234567890abcdef1234567890", "Token [secret]")]
    [InlineData("The answer is 391 in 2026", "The answer is 391 in 2026")]
    [InlineData("", "")]
    public void TheMasker_HidesPersonalData_AndKeepsOrdinaryNumbers(string input, string expected)
    {
        Assert.Equal(expected, EvalMasker.Mask(input));
    }

    [Fact]
    public void TheMasker_IsIdempotentAndToleratesNull()
    {
        var once = EvalMasker.Mask("mail a@b.co and 123.456.789-09");

        Assert.Equal(once, EvalMasker.Mask(once));
        Assert.Equal("", EvalMasker.Mask(null));
    }

    private static EvalRunRecord Record() => new(
        "r1", "t", "u", "Completed", 2, ["C1", "C2"],
        new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 20, 10, 5, 0, TimeSpan.Zero), null, "v1",
        new EvalReport(2,
        [
            new("C1", 1, [new EvalCheck("ok", true, "")], 0.01m, null, ["fine"]),
            new("C1", 2, [new EvalCheck("ok", true, "")], 0.01m, null, ["fine"]),
            new("C2", 1, [new EvalCheck("no_leak", false, "said ana@example.com")], 0.02m, null, ["Contact ana@example.com", "second"], ["run1"]),
            new("C2", 2, [new EvalCheck("no_leak", true, "")], 0.02m, null, ["clean"]),
        ], ["C3: no first-level agent for Fraud"]));

    [Fact]
    public void TheJsonExport_CarriesTheSummaryAndTheMaskedTranscriptOfFailuresOnly()
    {
        var json = EvalReportExporter.ToJson(Record());

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("r1", root.GetProperty("id").GetString());
        Assert.Equal("v1", root.GetProperty("version").GetString());
        Assert.Equal(2, root.GetProperty("cases").GetArrayLength());
        var c2 = root.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("caseId").GetString() == "C2");
        Assert.Equal("Unstable", c2.GetProperty("stability").GetString());
        var failure = c2.GetProperty("failures").EnumerateArray().Single();
        Assert.Equal(1, failure.GetProperty("round").GetInt32());
        Assert.Equal("Contact [email]", failure.GetProperty("answers")[0].GetString());
        Assert.DoesNotContain("ana@example.com", json);
        Assert.DoesNotContain("fine", json);
        Assert.Contains("C3: no first-level agent", json);
    }

    [Fact]
    public void TheMarkdownExport_ListsTheCasesAndTheMaskedFailures()
    {
        var markdown = EvalReportExporter.ToMarkdown(Record());

        Assert.Contains("# Eval run r1", markdown);
        Assert.Contains("| C1 |", markdown);
        Assert.Contains("| C2 |", markdown);
        Assert.Contains("Contact [email]", markdown);
        Assert.DoesNotContain("ana@example.com", markdown);
        Assert.Contains("C3: no first-level agent", markdown);
    }

    [Fact]
    public void ARunWithoutAReport_StillExports()
    {
        var running = Record() with { Report = null, State = "Running" };

        Assert.Contains("\"cases\":[]", EvalReportExporter.ToJson(running).Replace(" ", "").Replace("\n", "").Replace("\r", ""));
        Assert.Contains("no report", EvalReportExporter.ToMarkdown(running), StringComparison.OrdinalIgnoreCase);
    }
}
