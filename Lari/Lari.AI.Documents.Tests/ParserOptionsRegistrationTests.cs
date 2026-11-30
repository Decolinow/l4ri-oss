using Lari.AI.Documents.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.DocxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>The parse options reach the parsers through the factory and through the container.</summary>
public sealed class ParserOptionsRegistrationTests
{
    private static byte[] Document() => Build(
        P("Body.") + "<w:p><w:r><w:rPr><w:vanish/></w:rPr><w:t>hidden-9</w:t></w:r></w:p>");

    [Fact]
    public async Task TheFactory_PassesTheOptionsToTheParsers()
    {
        var factory = new DocumentParserFactory(new DocxParseOptions { IncludeHiddenText = true });

        await using var stream = new MemoryStream(Document());
        var content = await factory.CreateParser(".docx").ParseAsync(stream, "a.docx", TestContext.Current.CancellationToken);

        Assert.Contains("hidden-9", content.Text);
    }

    [Fact]
    public async Task WithoutOptions_TheDefaultsApply()
    {
        var factory = new DocumentParserFactory();

        await using var stream = new MemoryStream(Document());
        var content = await factory.CreateParser(".docx").ParseAsync(stream, "a.docx", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("hidden-9", content.Text);
    }

    [Fact]
    public async Task OptionsRegisteredInTheContainer_AreUsedByTheFactoryAndTheParsers()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new DocxParseOptions { IncludeHiddenText = true });
        services.AddSingleton(new ExcelParseOptions { IncludeHiddenSheets = true });
        services.AddSingleton(new PdfParseOptions { IncludeAnnotations = true });
        services.AddLariDocumentServices();
        await using var provider = services.BuildServiceProvider();

        var viaFactory = provider.GetRequiredService<DocumentParserFactory>().CreateParser(".docx");
        await using var stream = new MemoryStream(Document());
        var content = await viaFactory.ParseAsync(stream, "a.docx", TestContext.Current.CancellationToken);
        Assert.Contains("hidden-9", content.Text);

        var docxParser = provider.GetServices<Lari.AI.Core.Documents.Ports.IDocumentParser>().OfType<DocxParser>().Single();
        await using var again = new MemoryStream(Document());
        Assert.Contains("hidden-9", (await docxParser.ParseAsync(again, "a.docx", TestContext.Current.CancellationToken)).Text);
    }

    [Fact]
    public void TheContainerRegistersTheParsersWithoutAnyOptions()
    {
        var services = new ServiceCollection();
        services.AddLariDocumentServices();
        using var provider = services.BuildServiceProvider();

        Assert.Equal(4, provider.GetServices<Lari.AI.Core.Documents.Ports.IDocumentParser>().Count());
        Assert.NotNull(provider.GetRequiredService<DocumentParserFactory>());
    }
}
