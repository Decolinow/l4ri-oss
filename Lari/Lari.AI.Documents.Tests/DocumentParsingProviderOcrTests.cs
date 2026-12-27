using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Xunit;

namespace Lari.AI.Documents.Tests;

/// <summary>
/// OCR on image attachments runs only for tenants that enabled the "tesseract" module
/// The OCR engine and the enablement store are fakes.
/// </summary>
public class DocumentParsingProviderOcrTests
{
    private const string OcrHeader = "--- OCR Extracted Text ---";

    private static byte[] CreateDocxWithImage()
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text("Body text")))));
            var image = main.AddImagePart(ImagePartType.Png);
            using var pixels = new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
            image.FeedData(pixels);
        }

        return stream.ToArray();
    }

    private static DocumentParsingProvider CreateProvider(
        CountingOcrService? ocr,
        CountingEnablementStore? store)
        => new(new DocumentParserFactory(), ocr, store);

    private static async Task<Lari.AI.Core.Documents.Domain.DocumentContent> ParseAsync(
        DocumentParsingProvider provider,
        string? tenantId)
    {
        using var stream = new MemoryStream(CreateDocxWithImage());
        return await provider.ParseAsync(stream, "image.docx", tenantId, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ParseAsync_WhenModuleEnabledForTenant_RunsOcr()
    {
        var ocr = new CountingOcrService();
        var store = new CountingEnablementStore().Enable("tenant-a");

        var content = await ParseAsync(CreateProvider(ocr, store), "tenant-a");

        Assert.Contains(OcrHeader, content.Text);
        Assert.Contains("recognised", content.Text);
        Assert.Equal(1, ocr.Calls);
        Assert.False(content.Metadata?.ContainsKey("ocr") ?? false);
    }

    [Fact]
    public async Task ParseAsync_WhenModuleDisabledForTenant_SkipsOcrAndMarksMetadata()
    {
        var ocr = new CountingOcrService();
        var store = new CountingEnablementStore().Enable("tenant-a");

        var content = await ParseAsync(CreateProvider(ocr, store), "tenant-b");

        Assert.DoesNotContain(OcrHeader, content.Text);
        Assert.Contains("Body text", content.Text);
        Assert.Equal("skipped_module_disabled", content.Metadata!["ocr"]);
        Assert.Equal(0, ocr.Calls);
    }

    [Fact]
    public async Task ParseAsync_EnablingOneTenantDoesNotEnableAnother()
    {
        var ocr = new CountingOcrService();
        var provider = CreateProvider(ocr, new CountingEnablementStore().Enable("tenant-a"));

        var a = await ParseAsync(provider, "tenant-a");
        var b = await ParseAsync(provider, "tenant-b");

        Assert.Contains(OcrHeader, a.Text);
        Assert.DoesNotContain(OcrHeader, b.Text);
        Assert.Equal(1, ocr.Calls);
    }

    [Fact]
    public async Task ParseAsync_WhenOcrServiceIsNotRegistered_IsTextOnlyWithoutEnablementLookup()
    {
        var store = new CountingEnablementStore().Enable("tenant-a");

        var content = await ParseAsync(CreateProvider(null, store), "tenant-a");

        Assert.DoesNotContain(OcrHeader, content.Text);
        Assert.False(content.Metadata?.ContainsKey("ocr") ?? false);
        Assert.Equal(0, store.Lookups);
    }

    [Fact]
    public async Task ParseAsync_WithoutTenant_DoesNotRunOcrAndMarksMetadata()
    {
        var ocr = new CountingOcrService();
        var store = new CountingEnablementStore();

        var content = await ParseAsync(CreateProvider(ocr, store), tenantId: null);

        Assert.DoesNotContain(OcrHeader, content.Text);
        Assert.Contains("Body text", content.Text);
        Assert.Equal("skipped_no_tenant", content.Metadata!["ocr"]);
        Assert.Equal(0, ocr.Calls);
        Assert.Equal(0, store.Lookups);
    }

    [Fact]
    public async Task ParseAsync_WithoutTenantAndWithoutEnablementStore_DoesNotRunOcr()
    {
        var ocr = new CountingOcrService();

        var content = await ParseAsync(CreateProvider(ocr, null), tenantId: null);

        Assert.DoesNotContain(OcrHeader, content.Text);
        Assert.Equal(0, ocr.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ParseAsync_WithABlankTenant_DoesNotRunOcr(string tenantId)
    {
        var ocr = new CountingOcrService();
        var store = new CountingEnablementStore().Enable(tenantId);

        var content = await ParseAsync(CreateProvider(ocr, store), tenantId);

        Assert.DoesNotContain(OcrHeader, content.Text);
        Assert.Equal("skipped_no_tenant", content.Metadata?["ocr"]);
        Assert.Equal(0, ocr.Calls);
    }

    [Fact]
    public async Task ParseAsync_WithoutEnablementStore_KeepsLegacyBehaviorAndRunsOcr()
    {
        var ocr = new CountingOcrService();

        var content = await ParseAsync(CreateProvider(ocr, null), "tenant-a");

        Assert.Contains(OcrHeader, content.Text);
        Assert.Equal(1, ocr.Calls);
    }

    [Fact]
    public async Task ParseAsync_TenantlessStreamOverload_DoesNotRunOcr()
    {
        var ocr = new CountingOcrService();
        var provider = CreateProvider(ocr, new CountingEnablementStore().Enable("tenant-a"));

        using var stream = new MemoryStream(CreateDocxWithImage());
        var content = await provider.ParseAsync(stream, "image.docx", TestContext.Current.CancellationToken);

        Assert.DoesNotContain(OcrHeader, content.Text);
        Assert.Equal("skipped_no_tenant", content.Metadata!["ocr"]);
        Assert.Equal(0, ocr.Calls);
    }

    [Fact]
    public async Task ParseAsync_TenantlessFileOverload_DoesNotRunOcr()
    {
        var ocr = new CountingOcrService();
        var provider = CreateProvider(ocr, null);
        var path = Path.Combine(Path.GetTempPath(), $"lari-ocr-{Guid.NewGuid():N}.docx");
        await File.WriteAllBytesAsync(path, CreateDocxWithImage(), TestContext.Current.CancellationToken);
        try
        {
            var content = await provider.ParseAsync(path, TestContext.Current.CancellationToken);

            Assert.DoesNotContain(OcrHeader, content.Text);
            Assert.Equal(0, ocr.Calls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Extractor_TenantlessOverload_DoesNotRunOcr()
    {
        var ocr = new CountingOcrService();
        var extractor = new DefaultDocumentContentExtractor(CreateProvider(ocr, null));

        using var stream = new MemoryStream(CreateDocxWithImage());
        var content = await extractor.ExtractAsync(stream, "image.docx", null, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(OcrHeader, content.Text);
        Assert.Equal(0, ocr.Calls);
    }

    [Fact]
    public async Task Extractor_TenantAwareOverloadForwardsTheTenant()
    {
        var ocr = new CountingOcrService();
        var extractor = new DefaultDocumentContentExtractor(
            CreateProvider(ocr, new CountingEnablementStore().Enable("tenant-a")));

        using var enabled = new MemoryStream(CreateDocxWithImage());
        var a = await extractor.ExtractAsync(
            "tenant-a", enabled, "image.docx", null, TestContext.Current.CancellationToken);
        using var disabled = new MemoryStream(CreateDocxWithImage());
        var b = await extractor.ExtractAsync(
            "tenant-b", disabled, "image.docx", null, TestContext.Current.CancellationToken);

        Assert.Contains(OcrHeader, a.Text);
        Assert.DoesNotContain(OcrHeader, b.Text);
        Assert.Equal(1, ocr.Calls);
    }

    [Fact]
    public async Task ParseAsync_WhenTheImageHasNoText_AddsNoOcrMarker()
    {
        var ocr = new CountingOcrService { Text = "   " };

        var content = await ParseAsync(CreateProvider(ocr, null), "tenant-a");

        Assert.DoesNotContain(OcrHeader, content.Text);
        Assert.DoesNotContain("[OCR from", content.Text);
        Assert.Equal("Body text", content.Text.Trim());
        Assert.Equal(1, ocr.Calls);
    }

    [Fact]
    public async Task ParseAsync_WhenTheOcrEngineFailsOnAnImage_KeepsTheDocumentAndMarksItPartial()
    {
        var ocr = new CountingOcrService { Failure = new InvalidOperationException("engine down") };

        var content = await ParseAsync(CreateProvider(ocr, null), "tenant-a");

        Assert.Contains("Body text", content.Text);
        Assert.DoesNotContain(OcrHeader, content.Text);
        Assert.Equal("partial", content.Metadata!["ocr"]);
    }

    private sealed class CountingOcrService : IOcrService
    {
        private int _calls;

        public string Text { get; init; } = "recognised text";

        public Exception? Failure { get; init; }

        public int Calls => _calls;

        public Task<string> ExtractTextAsync(
            byte[] imageBytes,
            string? contentType = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Failure is null ? Task.FromResult(Text) : Task.FromException<string>(Failure);
        }
    }

    private sealed class CountingEnablementStore : IModuleEnablementStore
    {
        private readonly HashSet<string> _enabledTenants = new(StringComparer.Ordinal);
        private int _lookups;

        public int Lookups => _lookups;

        public CountingEnablementStore Enable(string tenantId)
        {
            _enabledTenants.Add(tenantId);
            return this;
        }

        public ValueTask<ModuleEnablementRecord> GetAsync(
            string tenantId,
            string moduleName,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _lookups);
            var enabled = moduleName == "tesseract" && _enabledTenants.Contains(tenantId);
            return ValueTask.FromResult(new ModuleEnablementRecord(
                tenantId, moduleName, enabled, DateTimeOffset.UtcNow, "test"));
        }

        public ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(
            string tenantId,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ModuleEnablementRecord>>([]);

        public ValueTask UpsertAsync(
            ModuleEnablementRecord record,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
