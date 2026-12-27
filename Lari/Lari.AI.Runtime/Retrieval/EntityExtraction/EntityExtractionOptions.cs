using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Retrieval.EntityExtraction;

/// <summary>
/// Thresholds of the chat-model entity extraction (<c>Rag:EntityExtraction:*</c>, next to <c>Enabled</c>). The defaults keep
/// the graph small and cheap: few, named entities, one model call per several chunks.
/// </summary>
public sealed record EntityExtractionOptions
{
    /// <summary>Chunks per model call (<c>Rag:EntityExtraction:BatchSize</c>), 1 to 16. 1 is one call per chunk.</summary>
    public int BatchSize { get; init; } = 4;

    /// <summary>Entities kept per chunk (<c>Rag:EntityExtraction:MaxEntitiesPerChunk</c>), after the filter.</summary>
    public int MaxEntitiesPerChunk { get; init; } = 8;

    /// <summary>
    /// Chunks with fewer characters of prose than this are not sent to the model (<c>Rag:EntityExtraction:MinChunkCharacters</c>).
    /// Code fences, table rows, inline code and URLs do not count as prose.
    /// </summary>
    public int MinChunkCharacters { get; init; } = 80;

    /// <summary>
    /// A document keeps an entity that is not a person, organization, product or location only when it is extracted from at
    /// least this many of its chunks (<c>Rag:EntityExtraction:MinMentions</c>). 1 keeps everything. A document of at most 2 chunks always uses 1,
    /// because it cannot mention anything twice; the quality filter still removes junk.
    /// </summary>
    public int MinMentions { get; init; } = 2;

    /// <summary>Character budget of the chunk text of one batched call (a single larger chunk is sent alone, truncated to it).</summary>
    public int MaxBatchCharacters { get; init; } = 8000;

    /// <summary>
    /// The extraction profile (<c>Rag:EntityExtraction:Profile</c>): <c>legacy</c> (default) or <c>grounded</c>, which drops every entity
    /// whose name is not in the text of its chunk. Switching the default to <c>grounded</c> depends on the comparison of the real corpora.
    /// </summary>
    public string Profile { get; init; } = LegacyProfile;

    /// <summary>The <c>legacy</c> profile name.</summary>
    public const string LegacyProfile = "legacy";

    /// <summary>The <c>grounded</c> profile name.</summary>
    public const string GroundedProfile = "grounded";

    /// <summary>Whether the profile is <c>grounded</c>.</summary>
    public bool IsGrounded => string.Equals(Profile, GroundedProfile, StringComparison.OrdinalIgnoreCase);

    /// <summary>Binds the <c>Rag:EntityExtraction</c> section.</summary>
    public static EntityExtractionOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var defaults = new EntityExtractionOptions();
        return new EntityExtractionOptions
        {
            BatchSize = configuration.GetValue("Rag:EntityExtraction:BatchSize", defaults.BatchSize),
            MaxEntitiesPerChunk = configuration.GetValue("Rag:EntityExtraction:MaxEntitiesPerChunk", defaults.MaxEntitiesPerChunk),
            MinChunkCharacters = configuration.GetValue("Rag:EntityExtraction:MinChunkCharacters", defaults.MinChunkCharacters),
            MinMentions = configuration.GetValue("Rag:EntityExtraction:MinMentions", defaults.MinMentions),
            MaxBatchCharacters = configuration.GetValue("Rag:EntityExtraction:MaxBatchCharacters", defaults.MaxBatchCharacters),
            Profile = configuration.GetValue("Rag:EntityExtraction:Profile", defaults.Profile) ?? LegacyProfile
        }.Normalized();
    }

    /// <summary>The same options with every value clamped to a usable range, so a bad setting cannot stop ingestion.</summary>
    public EntityExtractionOptions Normalized() => this with
    {
        BatchSize = Math.Clamp(BatchSize, 1, 16),
        MaxEntitiesPerChunk = Math.Clamp(MaxEntitiesPerChunk, 1, 50),
        MinChunkCharacters = Math.Max(0, MinChunkCharacters),
        MinMentions = Math.Max(1, MinMentions),
        MaxBatchCharacters = Math.Max(500, MaxBatchCharacters),
        Profile = string.Equals(Profile?.Trim(), GroundedProfile, StringComparison.OrdinalIgnoreCase) ? GroundedProfile : LegacyProfile
    };
}
