using System.Text.RegularExpressions;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Retrieval.EntityExtraction;

namespace Lari.AI.Runtime.Memory.Graph.Extraction;

/// <summary>
/// Everything after the model answer that does not need a model: the grounding, vocabulary, sanity and confidence checks of the
/// grounded extraction, including the statement checks of <see cref="StatementGuards"/> (instructions to the extractor, questions,
/// hedges, jokes, hearsay, a first-person relation that is about another person) and the evidence of a relation
/// (<see cref="RelationEvidence"/>: any name of an endpoint, widened to the sentence when the quote leaves one out). The model's claims are only candidates; what leaves this class is what the code found in the text. A pure
/// function of (memory text, parsed answer, vocabulary, thresholds), so it is tested without a model.
/// </summary>
public static class ExtractionPipeline
{
    /// <summary>The grounding score of an exact match, a folded match.</summary>
    public const double ExactScore = 1.0;

    /// <summary>The grounding score of a match found only after folding the text.</summary>
    public const double NormalisedScore = 0.9;

    /// <summary>
    /// Turns the parsed model answer into the extraction the code can stand behind: keeps only entities and relations whose quotes are found in the memory text, within the vocabulary, at least <paramref name="minConfidence"/> confident and at most <paramref name="maxRelations"/> relations.
    /// </summary>
    public static MemoryGraphExtraction Run(
        MemoryGraphExtractionRequest request,
        RawExtraction raw,
        MemoryGraphVocabulary vocabulary,
        double minConfidence,
        int maxRelations,
        ExtractionStats seed)
    {
        var content = request.Content;
        var droppedUngrounded = 0;
        var droppedLow = 0;
        var droppedType = raw.DroppedEntityType + raw.DroppedRelationType;
        var droppedHypothetical = 0;
        var droppedIncompatible = 0;
        var storedNegated = 0;
        var guards = StatementGuards.Analyze(content);

        // ---- entities ----
        var byRef = new Dictionary<string, ExtractedEntity>(StringComparer.Ordinal);
        var byKey = new Dictionary<string, ExtractedEntity>(StringComparer.Ordinal);
        var refToKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var onlyHedged = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var entity in raw.Entities)
        {
            var name = StripTypeWord(entity.Name.Trim(), entity.Type);
            var statedAlias = SplitStatedAlias(content, ref name);
            if (EntityQualityFilter.RejectReason(name, entity.Type) is not null)
            {
                droppedType++;
                continue;
            }

            var evidence = EvidenceLocator.FindName(content, entity.Quote, name);
            var foldedName = TextFolding.Fold(name);
            if (evidence is null
                || foldedName.Length == 0
                || !TextFolding.ContainsFolded(TextFolding.FoldWithMap(evidence.Quote).Text, foldedName))
            {
                droppedUngrounded++;
                continue;
            }

            // What the memory says to the extractor, or asks, is not a statement of the user: nothing found there is kept.
            if (guards.InInstruction(evidence))
            {
                droppedUngrounded++;
                continue;
            }

            if (guards.InQuestion(evidence))
            {
                droppedHypothetical++;
                continue;
            }

            if (!IsProperNounSpan(content, evidence, name, entity.Type))
            {
                droppedType++;
                continue;
            }

            var grounding = evidence.Grounding == GroundingKind.Exact ? ExactScore : NormalisedScore;
            var confidence = Math.Round(Math.Min(entity.Confidence, grounding), 3);
            if (confidence < minConfidence)
            {
                droppedLow++;
                continue;
            }

            // Which of two spellings the model picks varies between runs; the kept name must not.
            (name, var otherSpelling) = EntityResolver.PreferredSpelling(content, name);
            var key = EntityResolver.CanonicalKey(entity.Type, name);
            var hedged = guards.HasHedge(evidence);
            onlyHedged[key] = hedged && onlyHedged.GetValueOrDefault(key, true);
            if (byKey.TryGetValue(key, out var existing))
            {
                // The same entity named twice in one memory: keep the better evidence.
                refToKey[entity.Ref] = key;
                if (confidence > existing.Confidence)
                {
                    var better = existing with { Evidence = evidence, Confidence = confidence };
                    byKey[key] = better;
                }

                continue;
            }

            var built = new ExtractedEntity(
                EntityResolver.EntityId(request.TenantId, request.UserId, key), name, entity.Type, key, [], evidence, confidence);
            var spellings = new[] { statedAlias, otherSpelling }.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (spellings.Length > 0)
            {
                built = built with { Aliases = spellings };
            }

            byKey[key] = built;
            refToKey[entity.Ref] = key;
        }

        // An alias the memory states itself ("Acme Logística (Acme)") is merged into one entity of that user.
        var entities = byKey.Values.ToList();
        var aliasOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in entities.GroupBy(entity => entity.Type))
        {
            var list = group.OrderByDescending(entity => entity.Name.Length).ToList();
            for (var i = 0; i < list.Count; i++)
            {
                for (var j = i + 1; j < list.Count; j++)
                {
                    if (!aliasOf.ContainsKey(list[j].CanonicalKey) && EntityResolver.StatesAlias(content, list[i].Name, list[j].Name))
                    {
                        aliasOf[list[j].CanonicalKey] = list[i].CanonicalKey;
                    }
                }
            }
        }

        if (aliasOf.Count > 0)
        {
            var merged = new Dictionary<string, ExtractedEntity>(StringComparer.Ordinal);
            foreach (var entity in entities)
            {
                if (aliasOf.ContainsKey(entity.CanonicalKey))
                {
                    continue;
                }

                var aliases = entity.Aliases
                    .Concat(aliasOf.Where(pair => pair.Value == entity.CanonicalKey).SelectMany(pair => byKey[pair.Key].Aliases.Prepend(byKey[pair.Key].Name)))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                merged[entity.CanonicalKey] = aliases.Length == entity.Aliases.Count ? entity : entity with { Aliases = aliases };
            }

            foreach (var (alias, primary) in aliasOf)
            {
                foreach (var reference in refToKey.Where(pair => pair.Value == alias).Select(pair => pair.Key).ToList())
                {
                    refToKey[reference] = primary;
                }
            }

            entities = merged.Values.ToList();
            byKey = merged;
        }

        foreach (var (reference, key) in refToKey)
        {
            if (byKey.TryGetValue(key, out var entity))
            {
                byRef[reference] = entity;
            }
        }

        // ---- relations ----
        var allEndpoints = byKey.Values.Select(entity => new EvidenceEndpoint(entity.Id, entity.Type, entity.Aliases.Prepend(entity.Name).ToArray())).ToList();
        EvidenceEndpoint EndpointOf(ExtractedEntity entity) => allEndpoints.First(endpoint => endpoint.Id == entity.Id);
        var candidates = new List<ExtractedRelation>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relation in raw.Relations)
        {
            if (!vocabulary.TryGetRelation(relation.Type, out var relationType))
            {
                droppedType++;
                continue;
            }

            if (relation.Modality != "actual")
            {
                droppedHypothetical++;
                continue;
            }

            var sourceIsUser = relation.Source == MemoryGraphVocabulary.UserSubject;
            ExtractedEntity? source = null;
            if (!sourceIsUser && !byRef.TryGetValue(relation.Source, out source))
            {
                droppedUngrounded++;
                continue;
            }

            if (!byRef.TryGetValue(relation.Target, out var target))
            {
                droppedUngrounded++;
                continue;
            }

            var sourceId = sourceIsUser ? MemoryGraphVocabulary.UserSubject : source!.Id;
            if (sourceId == target.Id)
            {
                droppedIncompatible++;
                continue;
            }

            var subjectType = sourceIsUser ? MemoryGraphVocabulary.UserSubject : source!.Type;
            if (!vocabulary.Accepts(relation.Type, subjectType, target.Type))
            {
                droppedIncompatible++;
                continue;
            }

            // The evidence has to hold the object, and the subject too unless it is the user: by any of the names the memory uses for
            // them ("NYC" for New York). A quote of the clause that leaves a name out is widened to the stretch of its sentence that
            // holds it (RelationEvidence), never beyond the sentence.
            var endpoints = new List<EvidenceEndpoint> { EndpointOf(target) };
            if (!sourceIsUser)
            {
                endpoints.Add(EndpointOf(source!));
            }

            var located = EvidenceLocator.Find(
                content, relation.Quote, folded => endpoints.All(endpoint => RelationEvidence.Contains(folded, endpoint)));
            var evidence = located is null
                ? null
                : RelationEvidence.Cover(
                    content,
                    located,
                    endpoints,
                    allEndpoints,
                    endpoint => endpoint.Id == target.Id ? relationType.Objects : relationType.Subjects);
            if (evidence is null)
            {
                droppedUngrounded++;
                continue;
            }

            if (guards.InInstruction(evidence))
            {
                droppedUngrounded++;
                continue;
            }

            if (guards.InQuestion(evidence) || guards.HasHedge(evidence))
            {
                droppedHypothetical++;
                continue;
            }

            if (sourceIsUser
                && relationType.Subjects.Contains("person", StringComparer.Ordinal)
                && !relationType.Objects.Contains("person", StringComparer.Ordinal)
                && StatementGuards.IsAboutAnotherPerson(
                    content,
                    evidence,
                    target.Name,
                    byKey.Values.Where(other => other.Type == "person" && other.Id != target.Id).SelectMany(other => other.Aliases.Prepend(other.Name))))
            {
                droppedIncompatible++;
                continue;
            }

            var grounding = evidence.Grounding == GroundingKind.Exact ? ExactScore : NormalisedScore;
            var endpointConfidence = sourceIsUser ? target.Confidence : Math.Min(source!.Confidence, target.Confidence);
            var confidence = Math.Round(Math.Min(Math.Min(relation.Confidence, grounding), endpointConfidence), 3);
            if (confidence < minConfidence)
            {
                droppedLow++;
                continue;
            }

            var polarity = relation.Polarity == "negated" ? RelationPolarity.Negated : RelationPolarity.Affirmed;
            var (from, to) = relationType.Symmetric && !sourceIsUser && string.CompareOrdinal(sourceId, target.Id) > 0
                ? (target.Id, sourceId)
                : (sourceId, target.Id);
            var id = EntityResolver.RelationId(request.MemoryId, from, relation.Type, to, polarity);
            if (!seen.Add(id))
            {
                continue;
            }

            candidates.Add(new ExtractedRelation(id, from, relation.Type, to, evidence, confidence, false, polarity));
        }

        var relations = candidates
            .OrderByDescending(relation => relation.Confidence)
            .ThenBy(relation => relation.Id, StringComparer.Ordinal)
            .Take(maxRelations)
            .ToList();
        storedNegated = relations.Count(relation => relation.Polarity == RelationPolarity.Negated);

        // An entity that the memory only names inside a joke, a plan, a hypothesis or hearsay, and that no kept relation uses, is
        // not something the user stated: the mention is dropped with its sentence, like the relations of that sentence.
        var used = relations.SelectMany(relation => new[] { relation.SourceId, relation.TargetId }).ToHashSet(StringComparer.Ordinal);
        var hedgedOnly = entities.Where(entity => onlyHedged.GetValueOrDefault(entity.CanonicalKey) && !used.Contains(entity.Id)).ToList();
        if (hedgedOnly.Count > 0)
        {
            droppedHypothetical += hedgedOnly.Count;
            entities = entities.Except(hedgedOnly).ToList();
        }

        var stats = seed with
        {
            ModelEntities = raw.Entities.Count + raw.DroppedEntityType,
            ModelRelations = raw.Relations.Count + raw.DroppedRelationType,
            DroppedUngrounded = droppedUngrounded,
            DroppedLowConfidence = droppedLow,
            DroppedType = droppedType,
            DroppedHypothetical = droppedHypothetical,
            DroppedIncompatible = droppedIncompatible,
            StoredNegated = storedNegated
        };
        return new MemoryGraphExtraction(entities.OrderBy(entity => entity.Evidence.Start).ThenBy(entity => entity.Id, StringComparer.Ordinal).ToList(), relations, stats);
    }

    private static readonly Regex LeadingTypeWord = new(
        @"^(?:projeto|project|proyecto|projet|evento|event)\s+(?=[^\s])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// A model that copies "projeto Zephyr" as the name of a project has named it with the word that says what it is: the entity is
    /// <c>Zephyr</c>. Only a leading word of that kind in front of a capitalised name, only for a project or an event, and only when a
    /// name of at least two characters remains.
    /// </summary>
    internal static string StripTypeWord(string name, string type)
    {
        if (type is not ("project" or "event"))
        {
            return name;
        }

        var match = LeadingTypeWord.Match(name);
        return match.Success && name.Length - match.Length >= 2 && (char.IsUpper(name[match.Length]) || char.IsDigit(name[match.Length]))
            ? name[match.Length..].Trim()
            : name;
    }

    private static readonly Regex TrailingParenthetical = new(
        @"^(?<base>[^()]+?)\s*\((?<alias>[^()]{1,40})\)$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// A model that copies "Companhia Aurora de Energia (CAE)" as the name has named the entity and its alias in one string. When the
    /// memory states that pair itself ("A (B)"), the name becomes <c>A</c> and <c>B</c> is returned as its alias; otherwise the name is
    /// left as it is (and the quality filter rejects a name with parentheses).
    /// </summary>
    private static string? SplitStatedAlias(string content, ref string name)
    {
        var match = TrailingParenthetical.Match(name);
        if (!match.Success)
        {
            return null;
        }

        var baseName = match.Groups["base"].Value.Trim();
        var alias = match.Groups["alias"].Value.Trim();
        if (baseName.Length < 2 || alias.Length == 0 || !EntityResolver.StatesAlias(content, baseName, alias))
        {
            return null;
        }

        name = baseName;
        return alias;
    }

    /// <summary>
    /// F17: an entity of a proper-noun type (person, organization, place, product) must be a span that starts with an upper-case letter
    /// or a digit in the memory, unless it is one of the known lowercase names (git, docker, kubectl). A technology, project or event
    /// may be lower case.
    /// </summary>
    public static bool IsProperNounSpan(string content, Evidence evidence, string name, string type)
    {
        if (!MemoryGraphVocabulary.ProperNounTypes.Contains(type))
        {
            return true;
        }

        var foldedName = TextFolding.Fold(name);
        var quoteFolded = TextFolding.FoldWithMap(content[evidence.Start..evidence.End]);
        var index = 0;
        while (true)
        {
            index = quoteFolded.Text.IndexOf(foldedName, index, StringComparison.Ordinal);
            if (index < 0)
            {
                return EntityQualityFilter.IsKnownLowercaseName(name);
            }

            var before = index == 0 || quoteFolded.Text[index - 1] == ' ';
            var afterIndex = index + foldedName.Length;
            var after = afterIndex == quoteFolded.Text.Length || quoteFolded.Text[afterIndex] == ' ';
            if (before && after)
            {
                var original = content[evidence.Start + quoteFolded.Starts[index]];
                if (char.IsUpper(original) || char.IsDigit(original) || EntityQualityFilter.IsKnownLowercaseName(name))
                {
                    return true;
                }
            }

            index++;
        }
    }
}
