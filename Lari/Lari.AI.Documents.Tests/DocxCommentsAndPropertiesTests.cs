using Lari.AI.Documents.Tests.Fixtures;
using Xunit;
using static Lari.AI.Documents.Tests.Fixtures.DocxFixture;

namespace Lari.AI.Documents.Tests;

/// <summary>Review comments (opt-in) and the document properties returned as metadata.</summary>
public sealed class DocxCommentsAndPropertiesTests
{
    private static string Comment(int id, string author, string date, string text) =>
        $"<w:comment w:id=\"{id}\" w:author=\"{author}\" w:date=\"{date}\">{P(text)}</w:comment>";

    private static string Comments(params string[] comments) => $"<w:comments {Ns}>{string.Concat(comments)}</w:comments>";

    private static string Anchored(int id, string text) =>
        $"<w:commentRangeStart w:id=\"{id}\"/>{R(text)}<w:commentRangeEnd w:id=\"{id}\"/><w:r><w:commentReference w:id=\"{id}\"/></w:r>";

    private static byte[] Reviewed() => Build(
        P("Contract", "Heading1") +
        PX(R("The fee is ") + Anchored(0, "ten percent") + R(" of the price. ") + Anchored(1, "Payment is due in 30 days.")),
        new Parts
        {
            CommentsXml = Comments(
                Comment(0, "Ana Lima", "2026-05-02T10:00:00Z", "Confirm the rate with finance, ticket CMT-4471."),
                Comment(1, "Rui", "2026-05-03T09:30:00Z", "Too short."))
        });

    [Fact]
    public async Task Comments_AreIgnoredByDefault()
    {
        var text = await TextOf(Reviewed());

        Assert.DoesNotContain("CMT-4471", text);
        Assert.DoesNotContain("[^c", text);
        Assert.Contains("The fee is ten percent of the price. Payment is due in 30 days.", text);
    }

    [Fact]
    public async Task Comments_CanBeIncluded_WithMarkerAuthorDateAndAnchor()
    {
        var text = await TextOf(Reviewed(), new DocxParseOptions { IncludeComments = true });

        Assert.Contains("The fee is ten percent[^c1] of the price. Payment is due in 30 days.[^c2]", text);
        Assert.Contains("# Comments\n[^c1]: Ana Lima (2026-05-02): Confirm the rate with finance, ticket CMT-4471. (on: \"ten percent\")", text);
        Assert.Contains("[^c2]: Rui (2026-05-03): Too short. (on: \"Payment is due in 30 days.\")", text);
    }

    [Fact]
    public async Task CommentRangeAcrossParagraphs_KeepsTheTextOfBoth()
    {
        var body =
            PX("<w:commentRangeStart w:id=\"0\"/>" + R("First half.")) +
            PX(R("Second half.") + "<w:commentRangeEnd w:id=\"0\"/><w:r><w:commentReference w:id=\"0\"/></w:r>");

        var text = await TextOf(
            Build(body, new Parts { CommentsXml = Comments(Comment(0, "Ana", "2026-05-02T10:00:00Z", "Merge these.")) }),
            new DocxParseOptions { IncludeComments = true });

        Assert.Contains("(on: \"First half. Second half.\")", text);
    }

    [Fact]
    public async Task CommentWithoutAReference_OrWithoutText_AddsNothing()
    {
        var body = P("Plain paragraph.");
        var text = await TextOf(
            Build(body, new Parts { CommentsXml = Comments(Comment(0, "Ana", "2026-05-02T10:00:00Z", "Orphan comment ORPH-1.")) }),
            new DocxParseOptions { IncludeComments = true });

        Assert.DoesNotContain("ORPH-1", text);
        Assert.DoesNotContain("# Comments", text);
    }

    [Fact]
    public async Task CommentsAndTrackedDeletionsTogether_StayInTheirOwnPlaces()
    {
        var body = PX(R("Keep ") +
            "<w:del w:id=\"9\" w:author=\"Z\"><w:r><w:delText>old</w:delText></w:r></w:del>" + Anchored(0, "new") + R(" text."));
        var text = await TextOf(
            Build(body, new Parts { CommentsXml = Comments(Comment(0, "Ana", "2026-05-02T10:00:00Z", "Why new?")) }),
            new DocxParseOptions { IncludeComments = true, IncludeTrackedDeletions = true });

        Assert.Contains("Keep ~~old~~new[^c1] text.", text);
    }

    [Fact]
    public async Task DocumentProperties_AreReturnedAsMetadata()
    {
        var docx = Build(P("Body."), new Parts
        {
            CorePropertiesXml = CoreProperties(
                title: "Harbour Handbook", creator: "Ana Lima", subject: "Operations", keywords: "port; pilots", created: "2026-04-01T08:15:00Z")
        });

        var model = await ModelOf(docx);

        Assert.NotNull(model.Metadata);
        Assert.Equal("Harbour Handbook", model.Metadata!["title"]);
        Assert.Equal("Ana Lima", model.Metadata["author"]);
        Assert.Equal("Operations", model.Metadata["subject"]);
        Assert.Equal("port; pilots", model.Metadata["keywords"]);
        Assert.Equal("2026-04-01T08:15:00Z", model.Metadata["created"]);
        Assert.False(model.Metadata.ContainsKey("description"));
    }

    [Fact]
    public async Task DocumentWithoutProperties_HasNoMetadata_AndTheMetadataReachesParseAsync()
    {
        var plain = await ModelOf(Build(P("Body.")));
        Assert.Null(plain.Metadata);

        await using var stream = new MemoryStream(Build(P("Body."), new Parts { CorePropertiesXml = CoreProperties(title: "T") }));
        var content = await new DocxParser().ParseAsync(stream, "x.docx", TestContext.Current.CancellationToken);
        Assert.Equal("T", content.Metadata!["title"]);
    }
}
