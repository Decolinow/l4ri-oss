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
/// </summary>
public sealed record BillingOptions(
    UnpricedModelPolicy UnpricedModelPolicy = UnpricedModelPolicy.Warn,
    int CatalogStaleAfterDays = BillingOptions.DefaultCatalogStaleAfterDays,
    bool RecordGenerationUsage = true)
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Lari:Billing";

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
        return new BillingOptions(policy, staleAfter, record);
    }
}
