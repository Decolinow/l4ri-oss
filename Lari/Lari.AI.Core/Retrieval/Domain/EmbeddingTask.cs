using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// The task an embedding request is made for, in words that do not belong to one provider. Embedding models that are trained
/// with separate query and document roles give better matches when told which one a text is; retrieval sets the task on every
/// request through <see cref="EmbeddingGenerationOptions.AdditionalProperties"/> under <see cref="OptionKey"/>, and a provider
/// that has the concept maps it (the Gemini generator does). A provider without it ignores the key.
/// </summary>
public static class EmbeddingTask
{
    /// <summary>Key in <see cref="EmbeddingGenerationOptions.AdditionalProperties"/> that carries the task: <c>lari.embedding.task</c>.</summary>
    public const string OptionKey = "lari.embedding.task";

    /// <summary>The text is a search query: <c>retrieval_query</c>.</summary>
    public const string Query = "retrieval_query";

    /// <summary>The text is a document or chunk to be searched: <c>retrieval_document</c>.</summary>
    public const string Document = "retrieval_document";

    /// <summary>Options that tell the model the texts are search queries.</summary>
    public static EmbeddingGenerationOptions ForQuery() => For(Query);

    /// <summary>Options that tell the model the texts are documents to be searched.</summary>
    public static EmbeddingGenerationOptions ForDocument() => For(Document);

    private static EmbeddingGenerationOptions For(string task)
        => new() { AdditionalProperties = new AdditionalPropertiesDictionary { [OptionKey] = task } };
}
