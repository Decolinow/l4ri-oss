namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>Where the suggested description of a document came from.</summary>
public static class RagDescriptionSource
{
    /// <summary>No description was suggested.</summary>
    public const string None = "none";
    /// <summary>The description was built from the text by rules, without a model.</summary>
    public const string Heuristic = "heuristic";
    /// <summary>The description was written by a chat model.</summary>
    public const string Llm = "llm";
}
