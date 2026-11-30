using Lari.AI.Core.Billing.Domain;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Reads host-configured embedding pricing overrides from the
/// <c>EmbeddingPricing:Overrides</c> configuration section. Each row is <c>Provider</c> + <c>ModelName</c> +
/// optional <c>PricePer1M</c> (defaults to 0) + optional <c>Currency</c>
/// (defaults to USD). Malformed rows (missing provider/model, unparsable price)
/// are skipped so one bad entry never crashes startup.
/// </summary>
public static class EmbeddingPricingBinder
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "EmbeddingPricing:Overrides";

    /// <summary>Reads the embedding price overrides from the configuration.</summary>
    public static IReadOnlyList<EmbeddingPricing> Bind(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        if (!section.Exists())
        {
            return [];
        }

        var overrides = new List<EmbeddingPricing>();
        foreach (var child in section.GetChildren())
        {
            var provider = child["Provider"];
            var modelName = child["ModelName"];
            if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(modelName))
            {
                continue;
            }

            var price = decimal.TryParse(
                child["PricePer1M"],
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var parsed)
                ? parsed
                : 0m;
            var currency = string.IsNullOrWhiteSpace(child["Currency"]) ? "USD" : child["Currency"]!;

            overrides.Add(new EmbeddingPricing(provider.Trim(), modelName.Trim(), price, currency.Trim()));
        }

        return overrides;
    }

    /// <summary>
    /// Binds the configured rows as store records. Hosts with durable pricing
    /// adapters can pass these records as initial seeds; adapters must preserve
    /// an administrator's persisted value when the same provider/model already
    /// exists.
    /// </summary>
    public static IReadOnlyList<EmbeddingPricingOverride> BindOverrides(IConfiguration configuration)
        => Bind(configuration)
            .Select(pricing => new EmbeddingPricingOverride(
                CreateConfigurationId(pricing.Provider, pricing.ModelName),
                pricing.Provider,
                pricing.ModelName,
                pricing.PricePer1M,
                pricing.Currency,
                DateTimeOffset.UtcNow,
                "config"))
            .ToArray();

    private static Guid CreateConfigurationId(string provider, string modelName)
    {
        var key = $"l4ri:embedding-pricing-config:{provider.ToUpperInvariant()}\0{modelName.ToUpperInvariant()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }
}
