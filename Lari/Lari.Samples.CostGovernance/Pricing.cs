using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;

namespace Lari.Samples.CostGovernance;

/// <summary>One tier of a model price in the table file.</summary>
public sealed record TierRow(
    long MinimumPromptTokens, decimal PricePer1MInput, decimal PricePer1MOutput, decimal? PricePer1MCacheRead, decimal? PricePer1MCacheWrite);

/// <summary>One model row of the table file.</summary>
public sealed record ModelRow(
    string Model, decimal PricePer1MInput, decimal PricePer1MOutput, decimal? PricePer1MCacheRead, decimal? PricePer1MCacheWrite,
    IReadOnlyList<TierRow>? Tiers = null);

/// <summary>One embedding model row of the table file.</summary>
public sealed record EmbeddingRow(string Model, decimal PricePer1M);

/// <summary>
/// The price table (<c>data/pricing.json</c>): fictional models, so no real vendor price is implied. The file is the
/// user's own table in real mode.
/// </summary>
public sealed record PriceTable(string Provider, string Currency, IReadOnlyList<ModelRow> Models, IReadOnlyList<EmbeddingRow> Embeddings)
{
    /// <summary>Loads a table file.</summary>
    public static PriceTable Load(string path)
        => JsonSerializer.Deserialize<PriceTable>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException($"{path} is empty.");

    /// <summary>Loads the sample's own file from the application folder.</summary>
    public static PriceTable LoadSample() => Load(Path.Combine(AppContext.BaseDirectory, "data", "pricing.json"));

    /// <summary>The same table with one model's output price replaced (the what-if).</summary>
    public PriceTable WithOutputPrice(string model, decimal pricePer1M)
        => this with
        {
            Models = Models.Select(row => row.Model == model
                ? row with
                {
                    PricePer1MOutput = pricePer1M,
                    Tiers = row.Tiers?.Select(tier => tier with { PricePer1MOutput = pricePer1M }).ToList()
                }
                : row).ToList()
        };

    /// <summary>The row of a model.</summary>
    public ModelRow Row(string model) => Models.Single(row => row.Model == model);

    /// <summary>The library price object of a model.</summary>
    public ModelPricing ToPricing(string model)
    {
        var row = Row(model);
        return new ModelPricing(
            row.Model, row.PricePer1MInput, row.PricePer1MOutput, row.PricePer1MCacheRead, row.PricePer1MCacheWrite, Currency,
            row.Tiers?.Select(t => new ModelPricingTier(t.MinimumPromptTokens, t.PricePer1MInput, t.PricePer1MOutput, t.PricePer1MCacheRead, t.PricePer1MCacheWrite)).ToList());
    }

    /// <summary>
    /// The cost of a usage by plain arithmetic on the table, written independently of <c>ICostCalculator</c> so the sample can
    /// check the library against it: the tier is chosen by prompt size (input plus cache tokens), cache tokens fall back to
    /// the input rate when the row has no cache rate.
    /// </summary>
    public decimal ExpectedCost(string model, int input, int output, int cacheRead = 0, int cacheWrite = 0)
    {
        var row = Row(model);
        var prompt = (long)input + cacheRead + cacheWrite;
        var tier = row.Tiers?.Where(t => t.MinimumPromptTokens <= prompt).OrderByDescending(t => t.MinimumPromptTokens).FirstOrDefault();
        var inputRate = tier?.PricePer1MInput ?? row.PricePer1MInput;
        var outputRate = tier?.PricePer1MOutput ?? row.PricePer1MOutput;
        var readRate = (tier is null ? row.PricePer1MCacheRead : tier.PricePer1MCacheRead) ?? inputRate;
        var writeRate = (tier is null ? row.PricePer1MCacheWrite : tier.PricePer1MCacheWrite) ?? inputRate;
        return (input * inputRate + output * outputRate + cacheRead * readRate + cacheWrite * writeRate) / 1_000_000m;
    }
}

/// <summary>Serves the table to <c>IPricingService</c> under the table's provider name.</summary>
public sealed class FilePricingProvider(PriceTable table) : IPricingProvider
{
    /// <inheritdoc />
    public string ProviderName => table.Provider;

    /// <inheritdoc />
    public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
        => Task.FromResult(table.Models.Any(row => row.Model == modelId) ? table.ToPricing(modelId) : null);

    /// <inheritdoc />
    public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IEnumerable<ModelPricing>>(table.Models.Select(row => table.ToPricing(row.Model)).ToList());
}
