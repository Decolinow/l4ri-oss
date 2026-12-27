using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Extensions.Web.Usage;

/// <summary>The cost of one run: the model calls of the ledger and the media it generated.</summary>
public sealed record UsageRunCost(string RunId, string? AgentId, decimal ModelCost, decimal MediaCost, int UnpricedRecords)
{
    /// <summary>Model and media together.</summary>
    public decimal Cost => ModelCost + MediaCost;
}

/// <summary>A sum of model and media cost that is not listed run by run.</summary>
public sealed record UsageCostPart(decimal ModelCost, decimal MediaCost, int UnpricedRecords)
{
    /// <summary>Model and media together.</summary>
    public decimal Cost => ModelCost + MediaCost;
}

/// <summary>The priced cost of the window in a currency other than the one of the report; it is in none of the report's sums.</summary>
public sealed record UsageCurrencyCost(string Currency, decimal ModelCost, decimal MediaCost)
{
    /// <summary>Model and media together.</summary>
    public decimal Cost => ModelCost + MediaCost;
}

/// <summary>
/// The cost of a window split by run. Every amount is in <c>Currency</c> (USD when any row is priced in USD), and <c>TotalCost</c> is the listed
/// runs plus <c>OtherRuns</c> plus <c>WithoutRun</c>. Rows priced in another currency are summed apart in <c>OtherCurrencies</c>, never converted.
/// A truncated report covers only the oldest rows of the window.
/// </summary>
public sealed record UsageByRunReport(
    DateTimeOffset Since,
    DateTimeOffset Until,
    decimal TotalCost,
    decimal ModelCost,
    decimal MediaCost,
    IReadOnlyList<UsageRunCost> Runs,
    UsageCostPart OtherRuns,
    UsageCostPart WithoutRun,
    bool Truncated,
    string Currency,
    IReadOnlyList<UsageCurrencyCost> OtherCurrencies);

internal static class UsageByRun
{
    private const int PageSize = 1000;
    private const string DefaultCurrency = "USD";

    // A null currency is a row without a price: it only counts as unpriced.
    private sealed record Entry(string? RunId, string? AgentId, string? Currency, decimal Model, decimal Media, int Unpriced);

    public static async Task<UsageByRunReport> BuildAsync(
        IEmbeddingUsageStore ledger,
        IGenerationUsageStore? generation,
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset until,
        int limit,
        int maxRows,
        CancellationToken cancellationToken)
    {
        var runs = new Dictionary<string, UsageRunCost>(StringComparer.Ordinal);
        var withoutRun = new UsageCostPart(0m, 0m, 0);
        var truncated = false;
        var entries = new List<Entry>();

        static string? CurrencyOf(decimal? cost, string? currency)
            => cost is null ? null : string.IsNullOrWhiteSpace(currency) ? DefaultCurrency : currency.Trim().ToUpperInvariant();

        void Add(string? runId, string? agentId, decimal model, decimal media, int unpriced)
        {
            if (string.IsNullOrWhiteSpace(runId))
            {
                withoutRun = new(withoutRun.ModelCost + model, withoutRun.MediaCost + media, withoutRun.UnpricedRecords + unpriced);
                return;
            }

            // The two stores may write the same id with and without hyphens.
            var key = Guid.TryParse(runId, out var id) ? id.ToString("D") : runId;
            var run = runs.GetValueOrDefault(key) ?? new UsageRunCost(key, null, 0m, 0m, 0);
            runs[key] = run with
            {
                AgentId = run.AgentId ?? agentId,
                ModelCost = run.ModelCost + model,
                MediaCost = run.MediaCost + media,
                UnpricedRecords = run.UnpricedRecords + unpriced
            };
        }

        var read = 0;
        UsagePageCursor? cursor = null;
        while (true)
        {
            var page = await ledger.ListPageAsync(tenantId, since, until, cursor, PageSize, cancellationToken);
            foreach (var row in page)
            {
                // The marker of an unpriced generation call: its generation row is counted below.
                if (row.Purpose == EmbeddingUsagePurpose.GenerationUnpriced) continue;
                entries.Add(new(row.RunId, row.AgentId, CurrencyOf(row.Cost, row.Currency), row.Cost ?? 0m, 0m, row.Cost is null ? 1 : 0));
            }

            read += page.Count;
            if (page.Count < PageSize) break;
            if (read >= maxRows) { truncated = true; break; }
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }

        read = 0;
        cursor = null;
        while (generation is not null)
        {
            var page = await generation.ListPageAsync(tenantId, since, until, cursor, PageSize, cancellationToken);
            foreach (var row in page) entries.Add(new(row.RunId, row.AgentId, CurrencyOf(row.Cost, row.LineItem.Currency), 0m, row.Cost ?? 0m, row.Unpriced ? 1 : 0));

            read += page.Count;
            if (page.Count < PageSize) break;
            if (read >= maxRows) { truncated = true; break; }
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }

        var currencies = entries.Where(entry => entry.Currency is not null).Select(entry => entry.Currency!).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var reported = currencies.Length == 0 || currencies.Contains(DefaultCurrency) ? DefaultCurrency : currencies[0];
        foreach (var entry in entries)
        {
            if (entry.Currency is null || entry.Currency == reported) Add(entry.RunId, entry.AgentId, entry.Model, entry.Media, entry.Unpriced);
        }

        var others = entries.Where(entry => entry.Currency is not null && entry.Currency != reported)
            .GroupBy(entry => entry.Currency!, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new UsageCurrencyCost(group.Key, group.Sum(entry => entry.Model), group.Sum(entry => entry.Media)))
            .ToArray();

        var ordered = runs.Values.OrderByDescending(run => run.Cost).ThenBy(run => run.RunId, StringComparer.Ordinal).ToArray();
        var rest = ordered.Skip(limit).ToArray();
        var modelCost = ordered.Sum(run => run.ModelCost) + withoutRun.ModelCost;
        var mediaCost = ordered.Sum(run => run.MediaCost) + withoutRun.MediaCost;
        return new UsageByRunReport(
            since, until, modelCost + mediaCost, modelCost, mediaCost,
            ordered.Take(limit).ToArray(),
            new UsageCostPart(rest.Sum(run => run.ModelCost), rest.Sum(run => run.MediaCost), rest.Sum(run => run.UnpricedRecords)),
            withoutRun,
            truncated,
            reported,
            others);
    }
}
