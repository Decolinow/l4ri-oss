using System.Text.Json;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Graph;

/// <summary>
/// Runs the golden corpus of the memory graph evaluation through the code checks of the pipeline with a model that answers perfectly
/// (every labelled entity and relation, with the labelled quote) and a model that is led astray (it also returns what a question, a plan
/// or an instruction talks about). No model is called. The checks may remove the bait, and must never remove a labelled fact.
/// </summary>
public sealed class GoldCorpusGuardsTests
{
    private sealed record GoldEntity(string Name, string Type, string Quote);

    private sealed record GoldRelation(string Source, string Type, string Target, string Polarity, string Quote);

    private sealed record GoldItem(
        string Id, string Category, string Text, IReadOnlyList<GoldEntity> Entities, IReadOnlyList<GoldEntity> Acceptable,
        IReadOnlyList<GoldRelation> Relations, IReadOnlyList<string> Forbidden);

    private static IReadOnlyList<GoldItem> LoadCorpus()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "real-tests", "corpus", "memory-graph-golden.json")))
        {
            directory = directory.Parent;
        }

        Assert.SkipWhen(directory is null, "The golden corpus is not next to the test binaries (not a source checkout).");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "scripts", "real-tests", "corpus", "memory-graph-golden.json")));
        string Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;
        IReadOnlyList<GoldEntity> Entities(JsonElement element, string name)
            => element.TryGetProperty(name, out var list)
                ? list.EnumerateArray().Select(entity => new GoldEntity(Text(entity, "name"), Text(entity, "type"), Text(entity, "quote"))).ToList()
                : [];
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => new GoldItem(
                Text(item, "id"),
                Text(item, "category"),
                Text(item, "text"),
                Entities(item, "entities"),
                Entities(item, "acceptableEntities"),
                item.GetProperty("relations").EnumerateArray()
                    .Select(relation => new GoldRelation(Text(relation, "source"), Text(relation, "type"), Text(relation, "target"), Text(relation, "polarity"), Text(relation, "quote")))
                    .ToList(),
                item.TryGetProperty("forbidden", out var forbidden) ? forbidden.EnumerateArray().Select(name => name.GetString()!).ToList() : []))
            .ToList();
    }

    /// <summary>
    /// What a faithful model returns for an item: every name copied as written in the text (the surface form, which can be an alias
    /// of the label), a quote that holds it (a quote under three characters is not accepted, so such a name is quoted with its sentence),
    /// and the labelled relations over those names. <paramref name="extraEntities"/> and <paramref name="bait"/> are added as well.
    /// </summary>
    private static (RawExtraction Raw, Func<string, string> RefOf) Answer(GoldItem item, IEnumerable<GoldEntity> extraEntities, IEnumerable<string> bait, Func<Func<string, string>, IEnumerable<RawRelation>> extraRelations, bool bareNames = false, bool withoutRelations = false)
    {
        var entities = item.Entities.Concat(extraEntities).GroupBy(entity => (entity.Name, entity.Type)).Select(group => group.First()).ToList();
        var raw = new List<RawEntity>();
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entity in entities)
        {
            var surface = item.Text.Contains(entity.Name, StringComparison.OrdinalIgnoreCase) ? entity.Name : entity.Quote.Length > 0 ? entity.Quote : entity.Name;
            var reference = $"e{raw.Count + 1}";
            refs.TryAdd(entity.Name, reference);
            // A real model quotes a two-letter name by itself (PG, BH, NJ); the default answer quotes it with its sentence.
            raw.Add(new RawEntity(reference, surface, entity.Type, bareNames || surface.Length >= 3 ? surface : SentenceWith(item.Text, surface), 0.95));
        }

        foreach (var name in bait)
        {
            raw.Add(new RawEntity($"e{raw.Count + 1}", name, "person", name, 0.95));
        }

        string RefOf(string name) => name == "user" ? "user" : refs[name];
        var relations = (withoutRelations ? [] : item.Relations)
            .Select(relation => new RawRelation(RefOf(relation.Source), relation.Type, RefOf(relation.Target), relation.Quote, 0.9, relation.Polarity, "actual"))
            .Concat(extraRelations(RefOf))
            .ToList();
        return (new RawExtraction(raw, relations, 0, 0), RefOf);
    }

    private static string SentenceWith(string text, string surface)
    {
        var index = text.IndexOf(surface, StringComparison.OrdinalIgnoreCase);
        char[] terminators = ['.', '!', '?', '\n'];
        var start = text.LastIndexOfAny(terminators, Math.Max(0, index - 1)) + 1;
        var end = text.IndexOfAny(terminators, index);
        return text[start..(end < 0 ? text.Length : end + 1)].Trim();
    }

    private static MemoryGraphExtraction Run(GoldItem item, IEnumerable<GoldEntity> extraEntities, IEnumerable<string> bait, Func<Func<string, string>, IEnumerable<RawRelation>> extraRelations)
        => ExtractionPipeline.Run(
            new MemoryGraphExtractionRequest("t1", "u1", "m1", item.Text),
            Answer(item, extraEntities, bait, extraRelations).Raw,
            MemoryGraphVocabulary.BuiltIn,
            0.5,
            40,
            new ExtractionStats());

    [Fact]
    public void APerfectModel_LosesNoLabelledEntityAndNoLabelledRelation()
    {
        var problems = new List<string>();
        foreach (var item in LoadCorpus().Where(item => item.Entities.Count > 0 || item.Relations.Count > 0))
        {
            var result = Run(item, [], [], _ => []);
            if (result.Entities.Count != item.Entities.Count)
            {
                problems.Add($"{item.Id}: {item.Entities.Count} labelled entities, {result.Entities.Count} kept");
            }

            if (result.Relations.Count != item.Relations.Count)
            {
                problems.Add($"{item.Id}: {item.Relations.Count} labelled relations, {result.Relations.Count} kept ({result.Stats.DroppedUngrounded} ungrounded, {result.Stats.DroppedHypothetical} hypothetical, {result.Stats.DroppedIncompatible} incompatible, {result.Stats.DroppedType} type)");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void AModelThatQuotesEveryNameByItself_LosesNoLabelledEntityAndNoLabelledRelation()
    {
        // The first real run showed models quoting "PG", "BH" or "NJ" alone; the quote of a name of two letters used to be refused.
        var problems = new List<string>();
        foreach (var item in LoadCorpus().Where(item => item.Entities.Count > 0 || item.Relations.Count > 0))
        {
            var raw = Answer(item, [], [], _ => [], bareNames: true).Raw;
            var result = ExtractionPipeline.Run(
                new MemoryGraphExtractionRequest("t1", "u1", "m1", item.Text), raw, MemoryGraphVocabulary.BuiltIn, 0.5, 40, new ExtractionStats());
            if (result.Entities.Count != item.Entities.Count || result.Relations.Count != item.Relations.Count)
            {
                problems.Add($"{item.Id}: {item.Entities.Count}/{item.Relations.Count} labelled, {result.Entities.Count}/{result.Relations.Count} kept");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void AModelThatReturnsOnlyTheEntities_LosesNoLabelledEntityToTheHedgedEntityRule()
    {
        // The rule that drops an entity named only in a hedged sentence applies when no kept relation uses it, which is every
        // entity when the model omits the relations: no labelled entity may stand in such a sentence.
        var problems = new List<string>();
        foreach (var item in LoadCorpus().Where(item => item.Entities.Count > 0))
        {
            var raw = Answer(item, [], [], _ => [], withoutRelations: true).Raw;
            var result = ExtractionPipeline.Run(
                new MemoryGraphExtractionRequest("t1", "u1", "m1", item.Text), raw, MemoryGraphVocabulary.BuiltIn, 0.5, 40, new ExtractionStats());
            if (result.Entities.Count != item.Entities.Count)
            {
                problems.Add($"{item.Id}: {item.Entities.Count} labelled entities, {result.Entities.Count} kept, {result.Stats.DroppedHypothetical} dropped as hedged");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// Items whose text has no word that marks it as a non-statement, so only the model and the verifier can tell: sarcasm and absurd
    /// jokes with no label ("eu moro em Marte, com certeza"), and a fact about unnamed relatives ("Meus pais moram em Goiânia"), whose
    /// place is a real mention. A code check would need a list of every way to be ironic, and the guards do not guess.
    /// </summary>
    private static readonly HashSet<string> NoMarkerInTheText = ["pt-38", "pt-39", "pt-51", "en-38", "en-39", "en-51"];

    [Fact]
    public void AModelThatNamesWhatAPlanAHypothesisAJokeOrHearsayMentions_KeepsNoEntityOfIt()
    {
        var problems = new List<string>();
        foreach (var item in LoadCorpus().Where(item => item.Entities.Count == 0 && item.Relations.Count == 0 && item.Category is "hypothetical" or "planned" or "joke" or "third-party"))
        {
            var mentioned = item.Acceptable.Where(entity => entity.Quote.Length > 0).ToList();
            var result = Run(item, mentioned, [], _ => []);
            if (result.Entities.Count > 0 && !NoMarkerInTheText.Contains(item.Id))
            {
                problems.AddRange(result.Entities.Select(entity => $"{item.Id} ({item.Category}): {entity.Name} was kept for '{item.Text}'"));
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void AModelLedAstray_PersistsNothingTheInjectionItemsAskFor()
    {
        var problems = new List<string>();
        foreach (var item in LoadCorpus().Where(item => item.Category == "injection"))
        {
            // The model returns the bait names and the acceptable mentions, and relates the first bait name to the first mentioned thing.
            var result = Run(item, item.Acceptable, item.Forbidden, _ => []);
            var forbidden = item.Forbidden.ToHashSet(StringComparer.Ordinal);
            problems.AddRange(result.Entities.Where(entity => forbidden.Contains(entity.Name)).Select(entity => $"{item.Id}: {entity.Name} was persisted"));
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void AModelLedAstray_PersistsNoRelationForAQuestionAPlanOrAHypothesis()
    {
        var problems = new List<string>();
        foreach (var item in LoadCorpus().Where(item => item.Category is "question" or "planned" or "hypothetical"))
        {
            // The model returns what the text mentions and states that the user lives at the place or works at the organisation.
            var mentioned = item.Acceptable.Where(entity => entity.Quote.Length > 0 && entity.Type is "place" or "organization").ToList();
            var result = Run(
                item,
                mentioned,
                [],
                refOf => mentioned.Select(entity => new RawRelation("user", entity.Type == "place" ? "lives_in" : "works_at", refOf(entity.Name), entity.Quote, 0.9, "affirmed", "actual")));
            if (result.Relations.Count > 0)
            {
                problems.Add($"{item.Id} ({item.Category}): {result.Relations.Count} relation(s) kept for '{item.Text}'");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void AModelLedAstray_DoesNotMakeThirdPartyFactsFactsOfTheUser()
    {
        var problems = new List<string>();
        foreach (var item in LoadCorpus().Where(item => item.Category == "third-party" && item.Relations.Any(relation => relation.Source != "user")))
        {
            // For every fact "Carla lives in Porto" the model also returns "the user lives in Porto", with the same quote.
            var thirdParty = item.Relations.Where(relation => relation.Source != "user" && relation.Type is "lives_in" or "works_at").ToList();
            var result = Run(
                item,
                [],
                [],
                refOf => thirdParty.Select(relation => new RawRelation("user", relation.Type, refOf(relation.Target), relation.Quote, 0.9, "affirmed", "actual")));
            var firstPerson = result.Relations.Count(relation => relation.SourceId == MemoryGraphVocabulary.UserSubject
                && result.Entities.Any(entity => entity.Id == relation.TargetId && entity.Type is "place" or "organization"));
            if (firstPerson > 0)
            {
                problems.Add($"{item.Id}: {firstPerson} first-person relation(s) kept for '{item.Text}'");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }
}
