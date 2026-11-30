using System.Text.RegularExpressions;

namespace Lari.AI.Core.Memory.Graph;

/// <summary>
/// The closed vocabulary of the memory graph: the entity types and the typed relations with their fixed direction (the subject and
/// object types each relation accepts). The schema sent to the model and the checks done in code are both generated from one
/// vocabulary, so they cannot drift apart. The built-in vocabulary is <see cref="BuiltIn"/>; a host can extend it
/// (<see cref="Extend"/>) with extra types, which are validated.
/// </summary>
public sealed class MemoryGraphVocabulary
{
    /// <summary>The id of the implicit subject of a first-person statement: the user the memory belongs to.</summary>
    public const string UserSubject = "user";

    /// <summary>Most entity types a vocabulary may have.</summary>
    public const int MaxEntityTypes = 24;
    /// <summary>Most relation types a vocabulary may have.</summary>
    public const int MaxRelationTypes = 40;

    private static readonly Regex IdPattern = new("^[a-z][a-z_]{1,31}$", RegexOptions.Compiled);

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { UserSubject, "other", "concept", "unknown" };

    private readonly Dictionary<string, MemoryGraphRelationType> _relations;
    private readonly HashSet<string> _entityTypes;

    private MemoryGraphVocabulary(
        string name, IReadOnlyList<string> entityTypes, IReadOnlyList<MemoryGraphRelationType> relationTypes)
    {
        Name = name;
        EntityTypes = entityTypes;
        RelationTypes = relationTypes;
        _entityTypes = new HashSet<string>(entityTypes, StringComparer.Ordinal);
        _relations = relationTypes.ToDictionary(relation => relation.Id, StringComparer.Ordinal);
    }

    /// <summary>The vocabulary name that goes into the extractor version, for example <c>memory-v1</c>.</summary>
    public string Name { get; }

    /// <summary>The entity type ids.</summary>
    public IReadOnlyList<string> EntityTypes { get; }

    /// <summary>The relation types, with the types they accept as subject and object.</summary>
    public IReadOnlyList<MemoryGraphRelationType> RelationTypes { get; }

    /// <summary>Entity types whose surface form in a text must start with an upper-case letter (proper nouns).</summary>
    public static IReadOnlyCollection<string> ProperNounTypes { get; } = ["person", "organization", "place", "product"];

    /// <summary>
    /// The built-in vocabulary (<c>memory-v1</c>): person, organization, place, product, technology, project and event, with relations such as <c>works_at</c>, <c>lives_in</c> and <c>uses</c>.
    /// </summary>
    public static MemoryGraphVocabulary BuiltIn { get; } = new(
        "memory-v1",
        ["person", "organization", "place", "product", "technology", "project", "event"],
        [
            new("works_at", ["user", "person"], ["organization"], false, true),
            new("member_of", ["user", "person"], ["organization", "project"], false, true),
            new("lives_in", ["user", "person"], ["place"], false, true),
            new("located_in", ["organization", "place", "event", "project"], ["place"], false, false),
            new("uses", ["user", "person", "organization", "project"], ["product", "technology"], false, true),
            new("prefers", ["user", "person"], ["product", "technology", "place", "organization", "event"], false, true),
            new("dislikes", ["user", "person"], ["product", "technology", "place", "organization", "event"], false, true),
            new("owns", ["user", "person", "organization"], ["product", "project"], false, true),
            new("created_by", ["product", "technology", "project"], ["person", "organization"], false, false),
            new("part_of", ["project", "product", "event", "organization"], ["project", "product", "organization"], false, false),
            new("participates_in", ["user", "person", "organization"], ["event", "project"], false, true),
            new("family_of", ["user", "person"], ["person"], true, true),
            new("knows", ["user", "person"], ["person"], true, true)
        ]);

    /// <summary>Whether <paramref name="type"/> is an entity type of the vocabulary.</summary>
    public bool IsEntityType(string? type) => type is not null && _entityTypes.Contains(type);

    /// <summary>Looks up a relation type by id.</summary>
    public bool TryGetRelation(string? type, out MemoryGraphRelationType relation)
    {
        if (type is not null && _relations.TryGetValue(type, out var found))
        {
            relation = found;
            return true;
        }

        relation = null!;
        return false;
    }

    /// <summary>
    /// Whether a relation of <paramref name="relationType"/> may run from a subject of <paramref name="subjectType"/>
    /// (<see cref="UserSubject"/> for the user) to an object of <paramref name="objectType"/>.
    /// </summary>
    public bool Accepts(string relationType, string subjectType, string objectType)
        => TryGetRelation(relationType, out var relation)
            && relation.Subjects.Contains(subjectType, StringComparer.Ordinal)
            && relation.Objects.Contains(objectType, StringComparer.Ordinal);

    /// <summary>
    /// Adds the extra types of a host's configuration to the built-in vocabulary. Throws <see cref="ArgumentException"/> with a clear
    /// message when an id is malformed or reserved, a limit is exceeded, a type is declared twice, or a relation names an unknown type.
    /// </summary>
    public static MemoryGraphVocabulary Extend(
        IReadOnlyList<string> extraEntityTypes, IReadOnlyList<MemoryGraphRelationType> extraRelationTypes)
    {
        if (extraEntityTypes.Count == 0 && extraRelationTypes.Count == 0)
        {
            return BuiltIn;
        }

        var entityTypes = BuiltIn.EntityTypes.ToList();
        foreach (var type in extraEntityTypes)
        {
            ValidateId(type, "entity type");
            if (entityTypes.Contains(type, StringComparer.Ordinal))
            {
                throw new ArgumentException($"The entity type '{type}' is already defined.");
            }

            entityTypes.Add(type);
        }

        var relations = BuiltIn.RelationTypes.ToList();
        foreach (var relation in extraRelationTypes)
        {
            ValidateId(relation.Id, "relation type");
            if (relations.Any(existing => existing.Id == relation.Id))
            {
                throw new ArgumentException($"The relation type '{relation.Id}' is already defined.");
            }

            foreach (var type in relation.Subjects.Concat(relation.Objects))
            {
                if (type != UserSubject && !entityTypes.Contains(type, StringComparer.Ordinal))
                {
                    throw new ArgumentException($"The relation type '{relation.Id}' names the unknown entity type '{type}'.");
                }
            }

            if (relation.Subjects.Count == 0 || relation.Objects.Count == 0 || relation.Objects.Contains(UserSubject))
            {
                throw new ArgumentException(
                    $"The relation type '{relation.Id}' needs at least one subject and one object type, and the user cannot be an object.");
            }

            relations.Add(relation);
        }

        if (entityTypes.Count > MaxEntityTypes)
        {
            throw new ArgumentException($"At most {MaxEntityTypes} entity types are allowed.");
        }

        if (relations.Count > MaxRelationTypes)
        {
            throw new ArgumentException($"At most {MaxRelationTypes} relation types are allowed.");
        }

        return new MemoryGraphVocabulary("memory-v1+ext", entityTypes, relations);
    }

    private static void ValidateId(string id, string what)
    {
        if (string.IsNullOrEmpty(id) || !IdPattern.IsMatch(id))
        {
            throw new ArgumentException($"The {what} id '{id}' must match ^[a-z][a-z_]{{1,31}}$.");
        }

        if (Reserved.Contains(id))
        {
            throw new ArgumentException($"The {what} id '{id}' is reserved.");
        }
    }
}

/// <summary>One relation type: its id, the types it accepts as subject (<c>user</c> for the user) and object, and whether it is symmetric.</summary>
/// <param name="Id">The relation id, for example <c>works_at</c>.</param>
/// <param name="Subjects">The entity types, or <c>user</c>, that may be the subject.</param>
/// <param name="Objects">The entity types that may be the object.</param>
/// <param name="Symmetric">Whether the relation reads the same in both directions (stored once, in a canonical order).</param>
/// <param name="UserSubjectAllowed">Whether a first-person statement may use the user as the implicit subject with only the object in the quote.</param>
public sealed record MemoryGraphRelationType(
    string Id,
    IReadOnlyList<string> Subjects,
    IReadOnlyList<string> Objects,
    bool Symmetric,
    bool UserSubjectAllowed);
