using Lari.AI.Core.Memory.Domain;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Memory;

/// <summary>
/// The language of the <c>$text</c> index of the memory collection. MongoDB stemming and stop words follow the <c>default_language</c> of the
/// index (and the <c>$language</c> of a query): <c>none</c> turns them off, which is what <c>simple</c> means; <c>english</c> and
/// <c>portuguese</c> are the built-in languages. MongoDB text search ignores case and diacritics, so accents never need folding here.
/// An index cannot change its <c>default_language</c> in place: the migration drops it and builds it again when the setting changed.
/// </summary>
internal static class MongoMemoryTextIndex
{
    /// <summary>What MongoDB uses for an index that sets no <c>default_language</c>.</summary>
    public const string ServerDefaultLanguage = "english";

    public static string Language(MemoryFullTextLanguage language) => language switch
    {
        MemoryFullTextLanguage.English => "english",
        MemoryFullTextLanguage.Portuguese => "portuguese",
        _ => "none"
    };

    /// <summary>
    /// True for the refusals a second replica gets when it drops or builds the text index at the same moment as the first one: the index
    /// already exists with other options, its build is running, or the drop met a build. The migration waits a moment and looks again.
    /// </summary>
    public static bool IsConcurrentIndexConflict(MongoCommandException exception)
        => exception.Code is 68 or 85 or 86 or 117 or 276 or 12587
            || exception.CodeName is "IndexAlreadyExists" or "IndexOptionsConflict" or "IndexKeySpecsConflict" or "ConflictingOperationInProgress"
                or "IndexBuildAborted" or "IndexBuildAlreadyInProgress" or "BackgroundOperationInProgressForNamespace";

    /// <summary>The existing text index of a collection (the index listing as documents), or null.</summary>
    public static BsonDocument? FindTextIndex(IEnumerable<BsonDocument> indexes)
        => indexes.FirstOrDefault(index => index.TryGetValue("key", out var key) && key.IsBsonDocument && key.AsBsonDocument.Contains("_fts"));

    /// <summary>The <c>default_language</c> an index was built with (the server default when it sets none).</summary>
    public static string ExistingLanguage(BsonDocument index)
        => index.TryGetValue("default_language", out var value) && value.IsString ? value.AsString : ServerDefaultLanguage;

    /// <summary>True when the existing index was built for another language than the setting asks for and has to be rebuilt.</summary>
    public static bool NeedsRebuild(BsonDocument? existingTextIndex, MemoryFullTextLanguage wanted)
        => existingTextIndex is not null
            && !string.Equals(ExistingLanguage(existingTextIndex), Language(wanted), StringComparison.Ordinal);
}
