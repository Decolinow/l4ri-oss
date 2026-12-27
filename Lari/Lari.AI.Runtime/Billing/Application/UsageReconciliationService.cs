using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>The ledger cost of rows that belong to no run, by where it came from.</summary>
/// <param name="Chat">Chat completions.</param>
/// <param name="Memory">Memory embeddings and memory graph calls.</param>
/// <param name="Rag">Document ingestion and search embeddings.</param>
/// <param name="Chunking">Semantic chunking.</param>
/// <param name="Other">The other supporting model calls (query expansion, reranking, entity extraction, summaries, images, guardrails).</param>
public sealed record UsageCostWithoutRun(decimal Chat, decimal Memory, decimal Rag, decimal Chunking, decimal Other)
{
    /// <summary>All of them together.</summary>
    public decimal Total => Chat + Memory + Rag + Chunking + Other;
}

/// <summary>The groups of one currency; <c>Total</c> is <c>Runs</c> plus <c>NoRun</c> plus <c>Generation</c> plus <c>WhatsApp</c>.</summary>
/// <param name="Currency">The currency of the amounts.</param>
/// <param name="Runs">Ledger cost of the rows of a run, delegated runs counted under their root run.</param>
/// <param name="NoRun">Ledger cost of the rows of no run.</param>
/// <param name="Generation">Cost of the media generation ledger, with or without a run.</param>
/// <param name="Total">The sum of the groups.</param>
/// <param name="WhatsApp">
/// Real (not simulated) WhatsApp spend of the calendar months (UTC) the window touches, as the channel screen counts it; BRL only.
/// </param>
public sealed record UsageReconciliationCurrency(
    string Currency, decimal Runs, UsageCostWithoutRun NoRun, decimal Generation, decimal Total, decimal WhatsApp = 0m);

/// <summary>Where the spend of a window comes from. Currencies are never added together.</summary>
/// <param name="Since">Start of the window.</param>
/// <param name="Until">End of the window (inclusive).</param>
/// <param name="RunsCount">Run trees with a ledger row in the window, whoever started them.</param>
/// <param name="Unpriced">Calls with no price; they are in no amount.</param>
/// <param name="Currencies">The groups of each currency with a priced call.</param>
/// <param name="RawPurgedBefore">Set when the window starts before it: retention deleted the raw rows of earlier days, so the groups miss them while the usage report still has them.</param>
/// <param name="Truncated">True when a store without in-database aggregation stopped at its row cap.</param>
public sealed record UsageReconciliationReport(
    DateTimeOffset Since,
    DateTimeOffset Until,
    int RunsCount,
    long Unpriced,
    IReadOnlyList<UsageReconciliationCurrency> Currencies,
    DateOnly? RawPurgedBefore,
    bool Truncated);

/// <summary>Splits the spend of the usage report by run, by rows of no run and by media generation, from the raw ledgers, and adds WhatsApp messages.</summary>
public sealed class UsageReconciliationService
{
    // The WhatsApp price tables are in BRL and a stored charge names no currency.
    private const string WhatsAppCurrency = "BRL";

    private readonly IEmbeddingUsageStore? _ledger;
    private readonly IGenerationUsageStore? _generation;
    private readonly IUsageRollupStore? _rollups;
    private readonly long _maxRows;
    private readonly IWhatsAppSpendStore? _whatsApp;

    /// <summary>Creates the service.</summary>
    public UsageReconciliationService(
        IEmbeddingUsageStore? ledger = null,
        IGenerationUsageStore? generation = null,
        IUsageRollupStore? rollups = null,
        UsageAnalyticsOptions? options = null,
        IWhatsAppSpendStore? whatsApp = null)
    {
        _whatsApp = whatsApp;
        _ledger = ledger;
        _generation = generation;
        _rollups = rollups;
        _maxRows = (options ?? new UsageAnalyticsOptions()).MaxLedgerRows;
    }

    /// <summary>The reconciliation of the tenant inside the window (both bounds inclusive).</summary>
    public async ValueTask<UsageReconciliationReport> GetReportAsync(
        string tenantId, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken = default)
    {
        var end = until >= DateTimeOffset.MaxValue ? until : until.AddTicks(1); // exclusive
        var sums = new Dictionary<string, UsageReconciliationCurrency>(StringComparer.OrdinalIgnoreCase);
        var runs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unpriced = 0L;
        var truncated = false;

        UsageReconciliationCurrency Of(string currency)
            => sums.GetValueOrDefault(currency) ?? new UsageReconciliationCurrency(currency, 0m, new UsageCostWithoutRun(0m, 0m, 0m, 0m, 0m), 0m, 0m);

        if (_ledger is not null)
        {
            var ledger = await _ledger.AggregateForReconciliationAsync(tenantId, since, end, _maxRows, cancellationToken);
            truncated |= ledger.Truncated;
            foreach (var row in ledger.Rows)
            {
                // The marker of an unpriced generation call: its generation row is counted below.
                if (row.Purpose == EmbeddingUsagePurpose.GenerationUnpriced) continue;
                unpriced += row.UnpricedCalls;
                if (row.RunKey.Length > 0) runs.Add(Guid.TryParse(row.RunKey, out var id) ? id.ToString("D") : row.RunKey);
                if (row.Calls <= row.UnpricedCalls) continue;

                var sum = Of(row.Currency);
                sum = row.RunKey.Length > 0
                    ? sum with { Runs = sum.Runs + row.Cost }
                    : sum with { NoRun = Add(sum.NoRun, row.Purpose, row.Cost) };
                sums[row.Currency] = sum with { Total = sum.Total + row.Cost };
            }
        }

        if (_generation is not null)
        {
            var generation = await _generation.AggregateAsync(tenantId, since, end, _maxRows, cancellationToken);
            truncated |= generation.Truncated;
            foreach (var row in generation.Rows)
            {
                unpriced += row.Measures.UnpricedCalls;
                if (row.Measures.Calls <= row.Measures.UnpricedCalls) continue;

                var sum = Of(row.Currency);
                sums[row.Currency] = sum with { Generation = sum.Generation + row.Measures.Cost, Total = sum.Total + row.Measures.Cost };
            }
        }

        if (_whatsApp is not null)
        {
            var cost = await WhatsAppSpendAsync(_whatsApp, tenantId, since, until, cancellationToken);
            if (cost > 0m)
            {
                var sum = Of(WhatsAppCurrency);
                sums[WhatsAppCurrency] = sum with { WhatsApp = cost, Total = sum.Total + cost };
            }
        }

        DateOnly? purged = null;
        if (_rollups is not null
            && (await _rollups.GetTenantStateAsync(tenantId, cancellationToken)).RawPurgedBefore is { } watermark
            && UsageRollupFold.DayOf(since) < watermark)
        {
            purged = watermark;
        }

        return new UsageReconciliationReport(
            since, until, runs.Count, unpriced,
            sums.Values.OrderBy(sum => sum.Currency, StringComparer.Ordinal).ToArray(),
            purged, truncated);
    }

    // The store keeps a month, not a time, per message: every month the window touches counts whole.
    private static async ValueTask<decimal> WhatsAppSpendAsync(
        IWhatsAppSpendStore store, string tenantId, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken)
    {
        var first = since.UtcDateTime.Year * 12 + since.UtcDateTime.Month - 1;
        var last = until.UtcDateTime.Year * 12 + until.UtcDateTime.Month - 1;
        var total = 0m;
        for (var index = first; index <= last; index++)
        {
            var month = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{index / 12:0000}-{index % 12 + 1:00}");
            var charges = await store.ListAsync(tenantId, month, simulated: false, cancellationToken);
            total += charges.Sum(charge => charge.Cost);
        }

        return total;
    }

    private static UsageCostWithoutRun Add(UsageCostWithoutRun sum, EmbeddingUsagePurpose purpose, decimal cost)
        => purpose switch
        {
            EmbeddingUsagePurpose.ChatCompletion => sum with { Chat = sum.Chat + cost },
            EmbeddingUsagePurpose.MemoryWrite or EmbeddingUsagePurpose.MemorySearch
                or EmbeddingUsagePurpose.MemoryGraphExtraction or EmbeddingUsagePurpose.MemoryGraphVerification
                => sum with { Memory = sum.Memory + cost },
            EmbeddingUsagePurpose.RagIngest or EmbeddingUsagePurpose.RagSearch => sum with { Rag = sum.Rag + cost },
            EmbeddingUsagePurpose.Chunking => sum with { Chunking = sum.Chunking + cost },
            _ => sum with { Other = sum.Other + cost }
        };
}
