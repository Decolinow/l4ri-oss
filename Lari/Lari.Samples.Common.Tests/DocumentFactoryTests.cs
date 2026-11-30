using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.Common.Tests;

public sealed class DocumentFactoryTests
{
    private static async Task<ServiceProvider> BuildAsync(IOcrServiceHolder? ocr = null)
    {
        var services = new ServiceCollection();
        if (ocr?.Service is { } service)
        {
            services.AddSingleton<IOcrService>(service);
        }

        services.AddLariSampleHost(new SampleOptions
        {
            EmbeddingGenerator = new BagOfWordsEmbeddingGenerator(),
            EmbeddingDimensions = BagOfWordsEmbeddingGenerator.Dimensions
        });
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, "in-memory-vector", "tesseract");
        return provider;
    }

    [Fact(Timeout = 120000)]
    public async Task A_generated_docx_is_read_back_with_its_heading_paragraph_and_table()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = await BuildAsync();
        var bytes = SampleDocumentFactory.Docx(
        [
            DocxBlock.Heading("Leave policy"),
            DocxBlock.Paragraph("Annual leave is twenty days."),
            DocxBlock.Table(["Plan", "Days"], ["Basic", "20"])
        ]);

        await using var stream = new MemoryStream(bytes);
        var content = await provider.GetRequiredService<IDocumentContentExtractor>()
            .ExtractAsync(SampleHostDefaults.TenantId, stream, "policy.docx", null, ct);

        Assert.Contains("# Leave policy", content.Text, StringComparison.Ordinal);
        Assert.Contains("Annual leave is twenty days.", content.Text, StringComparison.Ordinal);
        Assert.Contains("Basic", content.Text, StringComparison.Ordinal);
        Assert.Contains("20", content.Text, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task A_two_page_pdf_gives_chunks_that_cite_their_page_through_the_ingest_helper()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = await BuildAsync();
        var pdf = SampleDocumentFactory.Pdf(
        [
            ["# Handbook", string.Empty, "Page one explains the onboarding steps for new employees."],
            ["# Benefits", string.Empty, "Page two explains the annual leave of twenty days."]
        ]);
        var collection = await SampleIngest.CreateCollectionAsync(provider, "pdfs", cancellationToken: ct);

        var results = await SampleIngest.IngestAsync(
            provider, collection, [new SampleFile("Handbook.pdf", pdf)], new ChunkingOptions { MaxTokensPerChunk = 20 }, cancellationToken: ct);
        var found = await provider.GetRequiredService<IRagManagementService>()
            .SearchCollectionAsync("pdfs", SampleHostDefaults.TenantId, "annual leave twenty days", 3, cancellationToken: ct);

        Assert.True(results[0].Succeeded, results[0].ErrorCode);
        Assert.Equal(2, results[0].PageCount);
        var top = found[0];
        Assert.Contains("annual leave", top.Content, StringComparison.OrdinalIgnoreCase);
        // The parser reads a page top to bottom, so the chunk of page two is labelled page two.
        Assert.Equal("2", RagChunkLocation.FromMetadata(top.Metadata).PageLabel);
    }

    [Fact(Timeout = 120000)]
    public async Task A_generated_workbook_has_one_page_per_sheet()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = await BuildAsync();
        var bytes = SampleDocumentFactory.Xlsx(
        [
            ("Q1", [["Item", "Amount"], ["Licenses", "120"]]),
            ("Q2", [["Item", "Amount"], ["Support", "80"]])
        ]);

        await using var stream = new MemoryStream(bytes);
        var content = await provider.GetRequiredService<IDocumentContentExtractor>()
            .ExtractAsync(SampleHostDefaults.TenantId, stream, "budget.xlsx", null, ct);

        Assert.Contains("Licenses", content.Text, StringComparison.Ordinal);
        Assert.Equal([1, 2], content.PageSpans!.Select(span => span.Page!.Value).Distinct().Order());
    }

    [Fact(Timeout = 120000)]
    public async Task An_image_embedded_in_a_docx_is_read_by_ocr_only_when_the_tenant_enabled_the_module()
    {
        var ct = TestContext.Current.CancellationToken;
        var png = SampleDocumentFactory.Png("scan-1");
        var fake = new FakeOcrService().Register(png, "Scanned table: total 42");
        await using var provider = await BuildAsync(new IOcrServiceHolder(fake));
        var docx = SampleDocumentFactory.Docx([DocxBlock.Paragraph("Cover note.")], [png]);

        await using var enabled = new MemoryStream(docx);
        var withOcr = await provider.GetRequiredService<IDocumentContentExtractor>()
            .ExtractAsync(SampleHostDefaults.TenantId, enabled, "scan.docx", null, ct);
        await using var other = new MemoryStream(docx);
        var withoutOcr = await provider.GetRequiredService<IDocumentContentExtractor>()
            .ExtractAsync("another-tenant", other, "scan.docx", null, ct);

        Assert.Contains("Scanned table: total 42", withOcr.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Scanned table", withoutOcr.Text, StringComparison.Ordinal);
        Assert.Equal("skipped_module_disabled", withoutOcr.Metadata!["ocr"]);
    }

    [Fact(Timeout = 120000)]
    public void Generated_png_files_are_valid_and_differ_by_seed()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var first = SampleDocumentFactory.Png("a");
        var second = SampleDocumentFactory.Png("b");

        Assert.Equal([0x89, 0x50, 0x4E, 0x47], first[..4]);
        Assert.NotEqual(FakeOcrService.Hash(first), FakeOcrService.Hash(second));
        Assert.Equal(first, SampleDocumentFactory.Png("a"));
    }

    private sealed record IOcrServiceHolder(IOcrService Service);
}
