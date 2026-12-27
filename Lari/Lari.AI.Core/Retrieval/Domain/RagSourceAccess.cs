namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>Whether the original file of a document may be downloaded.</summary>
public enum RagSourceAccess
{
    /// <summary>The tenant setting decides. The default.</summary>
    FollowTenant,

    /// <summary>The document is only used as a reference for answers: its file is never downloadable.</summary>
    ReferenceOnly
}
