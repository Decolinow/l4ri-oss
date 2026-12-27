using Xunit;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class GroundedEntityExtractorTests
{
    private static GraphEntity Entity(string name, string type = "organization")
        => new("entity-" + name.ToLowerInvariant().Replace(' ', '-'), name, type, name.ToLowerInvariant());

    private sealed class Scripted(params GraphEntity[][] perChunk) : IEntityExtractor
    {
        public string Name => "Scripted";
        public Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphEntity>>(perChunk[0]);
        public Task<IReadOnlyList<IReadOnlyList<GraphEntity>>> ExtractDocumentAsync(
            IReadOnlyList<string> chunks, string? tenantId, int maxParallelism, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<IReadOnlyList<GraphEntity>>>(perChunk.Select(c => (IReadOnlyList<GraphEntity>)c).ToArray());
    }

    [Fact]
    public async Task Drops_entities_that_are_not_in_the_chunk_text()
    {
        var extractor = new GroundedEntityExtractor(new Scripted([Entity("Acme Logística"), Entity("Globex")]));
        var result = await extractor.ExtractAsync("A Acme Logistica fechou o contrato.", CancellationToken.None);
        Assert.Equal(["Acme Logística"], result.Select(e => e.Name));
    }

    [Fact]
    public async Task Grounds_each_chunk_of_a_document_against_its_own_text()
    {
        var extractor = new GroundedEntityExtractor(new Scripted([Entity("Acme")], [Entity("Acme")]));
        var result = await extractor.ExtractDocumentAsync(["Acme builds rockets.", "Nothing here."], null, 2, CancellationToken.None);
        Assert.Single(result[0]);
        Assert.Empty(result[1]);
    }

    [Fact]
    public void A_name_inside_a_longer_word_is_not_grounded()
        => Assert.Empty(GroundedEntityExtractor.Ground("Acmeville is a town.", [Entity("Acme")]));

    [Fact]
    public void The_profile_is_legacy_unless_grounded_is_configured()
    {
        static EntityExtractionOptions Bind(string? value)
            => EntityExtractionOptions.FromConfiguration(new ConfigurationBuilder()
                .AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { ["Rag:EntityExtraction:Profile"] = value })
                .Build());

        Assert.Equal("legacy", Bind(null).Profile);
        Assert.Equal("legacy", Bind("nonsense").Profile);
        Assert.True(Bind("Grounded").IsGrounded);
    }
}
