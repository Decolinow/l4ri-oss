namespace Lari.AI.Core.Billing.Catalog;

/// <summary>
/// The price units each model kind can use: exactly the units its cost formula can compute from what a call reports
/// (<see cref="Lari.AI.Core.Billing.Domain.MediaCostFormula"/> for media, the token cost calculator for chat and
/// embeddings). The override validator rejects any other unit, the Pricing screen offers only these, and the formulas
/// read only these, so a price an administrator enters is a price that changes the cost.
/// <para>
/// A unit is either part of a <em>basis</em> (the one way the main quantity is billed: per image, per 1K characters,
/// per second/minute/hour, per token) or <em>additive</em> (per request, per input image, per input megapixel). One price list holds the units of
/// at most one basis, so it is never ambiguous which one bills.
/// </para>
/// </summary>
public static class PricingKindUnits
{
    /// <summary>The units that bill media duration; at most one may be priced.</summary>
    public static IReadOnlySet<string> Duration { get; } = Set(PricingUnits.PerSecond, PricingUnits.PerMinute, PricingUnits.PerHour);

    private static readonly UnitRules ChatRules = new(
        [Set(PricingUnits.Per1MInputTokens, PricingUnits.Per1MOutputTokens, PricingUnits.Per1MCacheReadTokens,
            PricingUnits.Per1MCacheWriteTokens, PricingUnits.Per1MCacheWrite1hTokens)],
        Set());

    private static readonly UnitRules EmbeddingRules = new([Set(PricingUnits.Per1MInputTokens)], Set());

    private static readonly Dictionary<string, UnitRules> Rules = new(StringComparer.Ordinal)
    {
        [PricingKinds.Chat] = ChatRules,
        [PricingKinds.Embedding] = EmbeddingRules,
        ["image"] = new(
            [
                Set(PricingUnits.PerImage),
                Set(PricingUnits.PerMegapixel),
                Set(PricingUnits.Per1MInputTokens, PricingUnits.Per1MImageInputTokens, PricingUnits.Per1MImageOutputTokens, PricingUnits.Per1MOutputTokens)
            ],
            Set(PricingUnits.PerInputImage, PricingUnits.PerInputMegapixel, PricingUnits.PerRequest)),
        ["speech"] = new(
            [
                Set(PricingUnits.Per1KCharacters),
                Duration,
                Set(PricingUnits.Per1MInputTokens, PricingUnits.Per1MAudioOutputTokens, PricingUnits.Per1MOutputTokens)
            ],
            Set(PricingUnits.PerRequest)),
        ["transcription"] = new(
            [
                Duration,
                Set(PricingUnits.Per1MAudioInputTokens, PricingUnits.Per1MInputTokens, PricingUnits.Per1MOutputTokens)
            ],
            Set(PricingUnits.PerRequest)),
        ["video"] = new([Duration], Set(PricingUnits.PerInputImage, PricingUnits.PerRequest)),
        ["avatar"] = new([Duration], Set(PricingUnits.PerRequest)),
        ["music"] = new([Duration], Set(PricingUnits.PerRequest)),
        ["voice"] = new([], Set(PricingUnits.PerRequest)),
        ["other"] = new(
            [Set(PricingUnits.PerImage), Set(PricingUnits.Per1KCharacters), Duration],
            Set(PricingUnits.PerInputImage, PricingUnits.PerRequest))
    };

    /// <summary>True for the kinds whose cost is not a per-token price (every kind but chat and embedding).</summary>
    public static bool IsMedia(string kind) => kind is not (PricingKinds.Chat or PricingKinds.Embedding);

    /// <summary>The kinds that have a price unit rule (every kind of <see cref="PricingKinds.All"/>).</summary>
    public static IEnumerable<string> Kinds => Rules.Keys;

    /// <summary>Every unit a price list of this kind may hold; empty for an unknown kind.</summary>
    public static IReadOnlySet<string> For(string kind)
        => Rules.TryGetValue(kind, out var rules) ? rules.All : Set();

    /// <summary>The basis groups of a kind, in the order the cost formula tries them.</summary>
    public static IReadOnlyList<IReadOnlySet<string>> Bases(string kind)
        => Rules.TryGetValue(kind, out var rules) ? rules.Bases : [];

    /// <summary>The additive units of a kind (a flat charge per request, per input image).</summary>
    public static IReadOnlySet<string> Additive(string kind)
        => Rules.TryGetValue(kind, out var rules) ? rules.Additive : Set();

    /// <summary>
    /// Why a price list cannot be used by the kind, or <c>null</c> when every unit is usable and the units do not mix
    /// two ways of billing the same quantity (for example per second and per minute).
    /// </summary>
    public static string? Validate(string kind, IEnumerable<string> units)
    {
        if (!Rules.TryGetValue(kind, out var rules)) return null;
        var used = units.ToList();
        var unusable = used.FirstOrDefault(unit => !rules.All.Contains(unit));
        if (unusable is not null)
        {
            return $"A {kind} model cannot be priced {Describe(unusable)}: its cost is computed from {string.Join(", ", rules.All.Order(StringComparer.Ordinal))}.";
        }

        if (!IsMedia(kind)) return null;
        var basesUsed = rules.Bases.Where(group => used.Any(group.Contains)).ToList();
        if (basesUsed.Count > 1)
        {
            return $"A {kind} price list uses one billing basis; remove the prices of all but one of: "
                + string.Join(" / ", basesUsed.Select(group => string.Join(", ", group.Order(StringComparer.Ordinal))));
        }

        if (basesUsed.Count == 1 && ReferenceEquals(basesUsed[0], Duration) && used.Count(Duration.Contains) > 1)
        {
            return "Price the duration with one unit only (per second, per minute or per hour), not several.";
        }

        return null;
    }

    private static string Describe(string unit) => unit.Replace('_', ' ');

    private static HashSet<string> Set(params string[] units) => new(units, StringComparer.Ordinal);

    private sealed class UnitRules
    {
        public UnitRules(IReadOnlyList<IReadOnlySet<string>> bases, IReadOnlySet<string> additive)
        {
            Bases = bases;
            Additive = additive;
            All = new HashSet<string>(bases.SelectMany(group => group).Concat(additive), StringComparer.Ordinal);
        }

        public IReadOnlyList<IReadOnlySet<string>> Bases { get; }

        public IReadOnlySet<string> Additive { get; }

        public IReadOnlySet<string> All { get; }
    }
}
