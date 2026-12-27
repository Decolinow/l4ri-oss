using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>What the runtime does with a call to a model that has no price.</summary>
public enum UnpricedModelPolicy
{
    /// <summary>The call proceeds, is recorded as unpriced and logged once per model (default).</summary>
    Warn,

    /// <summary>
    /// When a cost budget applies and the selected model has no price, the call is refused with
    /// <c>BudgetExceeded</c> before it is sent. Without a cost budget nothing is blocked.
    /// </summary>
    Block
}

/// <summary>
/// Billing behavior of the runtime, read from <c>Lari:Billing</c>. <paramref name="RecordGenerationUsage"/>
/// (<c>Lari:Billing:RecordGenerationUsage</c>, default <c>true</c>) switches the automatic cost recording of generation clients.
/// <paramref name="BlockSupportingCallsWhenBudgetCheckFails"/> (<c>Lari:Billing:BlockSupportingCallsWhenBudgetCheckFails</c>, default
/// <c>false</c>) decides what a supporting model call (query expansion, reranking, entity extraction, summarization) does when the budget
/// check itself fails (the budget store is down): by default the call goes ahead without a hold so a search or an ingestion keeps working,
/// with <c>true</c> it is skipped like a call whose budget is used up. Either way the failure is counted by
/// <c>lari.budget.check_failures</c>. <paramref name="CatalogPath"/> (<c>Lari:Billing:CatalogPath</c>, default none) names a file or a
/// folder of provider price files in the format of the bundled catalog; a valid file for a provider with a later <c>asOf</c> than the
/// bundled one wins over it, so prices can be refreshed without a new package version. <paramref name="CacheReadTokenWeight"/>
/// (<c>Lari:Billing:CacheReadTokenWeight</c>, 0 to 1, default 0.1) is how much a token read from the prompt cache counts against a token
/// budget: the price of a cache-read token relative to a normal input token.
/// </summary>
public sealed record BillingOptions(
    UnpricedModelPolicy UnpricedModelPolicy = UnpricedModelPolicy.Warn,
    int CatalogStaleAfterDays = BillingOptions.DefaultCatalogStaleAfterDays,
    bool RecordGenerationUsage = true,
    bool BlockSupportingCallsWhenBudgetCheckFails = false,
    string? CatalogPath = null,
    decimal CacheReadTokenWeight = Lari.AI.Core.Billing.Domain.TokenBudgetWeights.DefaultCacheReadWeight,
    int PricingOverridesCacheSeconds = BillingOptions.DefaultPricingOverridesCacheSeconds)
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Lari:Billing";

    /// <summary>Seconds the pricing service keeps its copy of the host's price overrides (0 reads the store on every resolution).</summary>
    public const int DefaultPricingOverridesCacheSeconds = 30;

    /// <summary>Age in days after which the bundled pricing catalog is reported as stale.</summary>
    public const int DefaultCatalogStaleAfterDays = 120;

    /// <summary>Binds the <c>Lari:Billing</c> section.</summary>
    public static BillingOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var value = section["UnpricedModelPolicy"];
        var policy = !string.IsNullOrWhiteSpace(value) && Enum.TryParse<UnpricedModelPolicy>(value.Trim(), ignoreCase: true, out var parsed)
            ? parsed
            : UnpricedModelPolicy.Warn;
        var staleAfter = int.TryParse(section["CatalogStaleAfterDays"], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var days) && days > 0
            ? days
            : DefaultCatalogStaleAfterDays;
        // On by default: a successful image, speech, video or avatar call made through a tenant-aware provider is costed and
        // written to the generation usage ledger. "false" hands out the provider clients undecorated.
        var record = !bool.TryParse(section["RecordGenerationUsage"], out var parsedRecord) || parsedRecord;
        var blockOnFailure = bool.TryParse(section["BlockSupportingCallsWhenBudgetCheckFails"], out var parsedBlock) && parsedBlock;
        var catalogPath = section["CatalogPath"];
        var weightText = section["CacheReadTokenWeight"];
        var weight = Lari.AI.Core.Billing.Domain.TokenBudgetWeights.DefaultCacheReadWeight;
        if (!string.IsNullOrWhiteSpace(weightText)
            && (!decimal.TryParse(weightText, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out weight)
                || weight < 0m || weight > 1m))
        {
            throw new InvalidOperationException($"{SectionName}:CacheReadTokenWeight must be a number from 0 to 1, but is '{weightText}'.");
        }

        var cacheSeconds = int.TryParse(section["PricingOverridesCacheSeconds"], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
            ? seconds
            : DefaultPricingOverridesCacheSeconds;

        return new BillingOptions(policy, staleAfter, record, blockOnFailure, string.IsNullOrWhiteSpace(catalogPath) ? null : catalogPath.Trim(), weight, cacheSeconds);
    }
}
