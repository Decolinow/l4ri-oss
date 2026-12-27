using System.Text;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Documents.Chunking;
using Xunit;

namespace Lari.AI.Documents.Tests;

public class HtmlAndEncodingTests
{
    private const string Page = """
        <!DOCTYPE html>
        <html lang="pt">
        <head>
          <meta charset="utf-8">
          <title>Pol&iacute;tica de f&eacute;rias</title>
          <style>body { color: red; } .x { display: none }</style>
          <script>var secret = "tracking <b>code</b>"; if (a < b) { go(); }</script>
        </head>
        <body>
          <nav><ul><li>Home</li><li>Contato</li></ul></nav>
          <!-- a comment that must not be indexed -->
          <h1>Benef&iacute;cios</h1>
          <p>A a&ccedil;&atilde;o de cora&ccedil;&atilde;o &amp; mente<br>continua&nbsp;aqui.</p>
          <h2>Regras</h2>
          <ul><li>Um</li><li>Dois<ul><li>Dois e meio</li></ul></li></ul>
          <table>
            <tr><th>Nome</th><th>Dias</th></tr>
            <tr><td>Ana</td><td>30</td></tr>
            <tr><td>Rui</td><td>20</td></tr>
          </table>
          <pre><code class="language-bash">echo "ola"
        exit 0</code></pre>
          <footer>Copyright footer text</footer>
          <script>document.write("late script")</script>
        </body>
        </html>
        """;

    private static async Task<DocumentContent> ParseAsync(string html)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(html));
        return await new HtmlParser().ParseAsync(stream, "page.html", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Html_BecomesTextWithoutTagsScriptsStylesOrNavigation()
    {
        var content = await ParseAsync(Page);

        Assert.Contains("ação", content.Text);
        Assert.Contains("coração", content.Text);
        Assert.Contains("& mente", content.Text);
        Assert.Contains("# Benefícios", content.Text);
        Assert.Contains("## Regras", content.Text);
        Assert.Contains("Ana", content.Text);
        Assert.Contains("echo \"ola\"", content.Text);
        Assert.Contains("Dois e meio", content.Text);
        foreach (var gone in new[] { "<", "&ccedil;", "secret", "color: red", "Home", "Contato", "comment", "Copyright", "late script" })
        {
            Assert.DoesNotContain(gone, content.Text);
        }

        Assert.Equal("Política de férias", content.Metadata!["title"]);
        Assert.Equal("utf-8", content.Metadata["encoding"]);
    }

    [Fact]
    public async Task Html_Headings_BecomeTheSectionPathOfTheChunks()
    {
        var content = await ParseAsync(Page);

        var chunks = await new MarkdownAwareChunker().ChunkAsync(content.Text, 500, 0, TestContext.Current.CancellationToken);

        Assert.Contains(chunks, chunk =>
            chunk.Content.Contains("Ana", StringComparison.Ordinal)
            && chunk.Metadata is not null
            && chunk.Metadata.TryGetValue("sectionPath", out var path)
            && path?.ToString() == "Benefícios > Regras");
    }

    [Fact]
    public async Task Html_WithUnclosedTagsAndALoneAngleBracket_StillYieldsTheText()
    {
        var content = await ParseAsync("<p>first <b>bold<p>second 3 < 5 and more<li>item one<li>item two");

        Assert.Contains("first bold", content.Text);
        Assert.Contains("second 3 < 5 and more", content.Text);
        Assert.Contains("item one", content.Text);
        Assert.Contains("item two", content.Text);
    }

    [Fact]
    public async Task Html_HiddenElements_AreNotExtracted()
    {
        var content = await ParseAsync("""
            <body style="display:none">
            <p>visible one</p>
            <div style="color: red; DISPLAY : none !important">secret-style <div>secret-nested</div></div>
            <span style='visibility:hidden'>secret-visibility</span>
            <p hidden>secret-attribute
            <p>visible two</p>
            <img hidden src="a.png"><br hidden>
            <p data-state="hidden" aria-hidden="true" style="max-display: none">visible three</p>
            <div hidden="until-found">visible four</div>
            </body>
            """);

        Assert.DoesNotContain("secret", content.Text);
        foreach (var kept in new[] { "visible one", "visible two", "visible three", "visible four" })
        {
            Assert.Contains(kept, content.Text);
        }
    }

    [Theory]
    [InlineData("scan.txt", "%PDF-1.7 ...")]
    [InlineData("sheet.csv", "PK\u0003\u0004rest")]
    [InlineData("notes.md", "abc\0def")]
    [InlineData("page.html", "%PDF-1.4")]
    public async Task TheExtractor_RefusesBinaryContentUnderATextExtension(string fileName, string bytes)
    {
        var extractor = new DefaultDocumentContentExtractor(new DocumentParsingProvider(new DocumentParserFactory()));
        using var stream = new MemoryStream(Encoding.Latin1.GetBytes(bytes));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => extractor.ExtractAsync(stream, fileName, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheExtractor_ParsesHtmlAndReadsAWindows1252FileWithItsAccents()
    {
        var extractor = new DefaultDocumentContentExtractor(new DocumentParsingProvider(new DocumentParserFactory()));
        using var html = new MemoryStream(Encoding.UTF8.GetBytes(Page));
        var fromHtml = await extractor.ExtractAsync(html, "saved.html", "text/html", TestContext.Current.CancellationToken);
        Assert.DoesNotContain("<h1>", fromHtml.Text);
        Assert.Contains("ação", fromHtml.Text);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var legacy = Encoding.GetEncoding(1252).GetBytes("nome;ação;coração\nJosé;1;2");
        using var csv = new MemoryStream(legacy);
        var fromCsv = await extractor.ExtractAsync(csv, "sheet.csv", "text/csv", TestContext.Current.CancellationToken);

        Assert.Equal("nome;ação;coração\nJosé;1;2", fromCsv.Text);
        Assert.Equal("windows-1252", fromCsv.Metadata!["encoding"]);
    }

    [Fact]
    public async Task TheExtractor_KeepsUtf8WithOrWithoutABomAndReadsUtf16()
    {
        var extractor = new DefaultDocumentContentExtractor(new DocumentParsingProvider(new DocumentParserFactory()));
        foreach (var (bytes, encoding) in new (byte[], string)[]
                 {
                     (Encoding.UTF8.GetBytes("ação"), "utf-8"),
                     ([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("ação")], "utf-8"),
                     ([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("ação")], "utf-16")
                 })
        {
            using var stream = new MemoryStream(bytes);
            var content = await extractor.ExtractAsync(stream, "a.txt", "text/plain", TestContext.Current.CancellationToken);
            Assert.Equal("ação", content.Text);
            Assert.Equal(encoding, content.Metadata!["encoding"]);
        }
    }

    [Fact]
    public async Task TheTextParser_AlsoFallsBackToWindows1252()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var stream = new MemoryStream(Encoding.GetEncoding(1252).GetBytes("# Título\n\nSão férias"));

        var content = await new TextParser().ParseAsync(stream, "a.md", TestContext.Current.CancellationToken);

        Assert.Contains("# Título", content.Text);
        Assert.Contains("São férias", content.Text);
    }
}
