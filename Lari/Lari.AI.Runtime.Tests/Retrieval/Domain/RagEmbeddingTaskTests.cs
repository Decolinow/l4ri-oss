using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>Ingestion embeds with the document task and search embeds with the query task, for models that tell the two roles apart.</summary>
public sealed class RagEmbeddingTaskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IngestionSendsTheDocumentTask_AndSearchSendsTheQueryTask()
    {
        var generator = new TaskCapturingGenerator();
        var service = new DefaultRagService(new TestVectorStore(), generator);

        await service.IngestAsync("docs", [new RagDocument("1", "Customers can request a refund.", null)], Ct);
        await service.SearchAsync("docs", "refund", 3, Ct);

        Assert.Equal([EmbeddingTask.Document, EmbeddingTask.Query], generator.Tasks);
        Assert.Equal("retrieval_document", EmbeddingTask.Document);
        Assert.Equal("retrieval_query", EmbeddingTask.Query);
    }

    [Fact]
    public async Task TheSectionPathIsPartOfTheEmbeddedText()
    {
        var generator = new TaskCapturingGenerator();
        var service = new DefaultRagService(new TestVectorStore(), generator);

        await service.IngestAsync(
            "docs",
            [new RagDocument("1", "Refunds take ten days.", new Dictionary<string, object> { [RagMetadataKeys.SectionPath] = "Policies > Refunds" })],
            Ct);

        var input = Assert.Single(generator.Inputs);
        Assert.Contains("Section: Policies > Refunds", input);
        Assert.EndsWith("Content: Refunds take ten days.", input);
    }

    private sealed class TaskCapturingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public List<string?> Tasks { get; } = [];

        public List<string> Inputs { get; } = [];

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var captured = values.ToList();
            Inputs.AddRange(captured);
            values = captured;
            Tasks.Add(options?.AdditionalProperties?[EmbeddingTask.OptionKey]?.ToString());
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
