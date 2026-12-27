using Lari.AI.Core.Documents.Domain;
using Xunit;

namespace Lari.AI.Documents.Tests;

public sealed class UnsupportedDocumentTypeTests
{
    [Fact]
    public void A_file_type_without_a_parser_is_refused_in_plain_words()
    {
        var refusal = Assert.Throws<UnsupportedDocumentTypeException>(() => new DocumentParserFactory().CreateParser(".zip"));

        Assert.Equal(".zip", refusal.Extension);
        Assert.StartsWith("Files of type '.zip' cannot be read.", refusal.Message, StringComparison.Ordinal);
    }
}
