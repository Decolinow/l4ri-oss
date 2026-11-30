using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.CostGovernance;

/// <summary>A chat session of the scripted workload: who, which agent and model, and the usage the provider reported.</summary>
public sealed record SessionUsage(int DaysAgo, string User, string Agent, string Model, int Input, int Output, int CacheRead, int CacheWrite);

/// <summary>A ledger row of the scripted workload that is not a session total.</summary>
public sealed record LedgerUsage(
    int DaysAgo, string User, string Agent, EmbeddingUsagePurpose Purpose, string Model,
    int Input, int Output, bool Unavailable = false, bool Partial = false, bool ViaRecorder = false);

/// <summary>The scripted workload: three users and two agents over ten days, plus supporting calls, embeddings and failures.</summary>
public static class Workload
{
    /// <summary>The tenant of the sample.</summary>
    public const string Tenant = SampleHostDefaults.TenantId;

    /// <summary>The users.</summary>
    public static readonly string[] Users = ["u-ana", "u-ben", "u-caio"];

    /// <summary>The two agents and their fixed ids (the report names agents by id).</summary>
    public static readonly IReadOnlyDictionary<string, Guid> AgentIds = new Dictionary<string, Guid>
    {
        ["support-bot"] = Guid.Parse("00000000-0000-0000-0000-0000000000a1"),
        ["analyst"] = Guid.Parse("00000000-0000-0000-0000-0000000000a2")
    };

    /// <summary>The model each agent uses.</summary>
    public static readonly IReadOnlyDictionary<string, string> AgentModels = new Dictionary<string, string>
    {
        ["support-bot"] = "aurora-small",
        ["analyst"] = "aurora-large"
    };

    /// <summary>The chat sessions: one per user and day, ten days ago to today.</summary>
    public static IReadOnlyList<SessionUsage> Sessions()
    {
        var list = new List<SessionUsage>();
        for (var daysAgo = 9; daysAgo >= 0; daysAgo--)
        {
            for (var u = 0; u < Users.Length; u++)
            {
                var agent = (daysAgo + u) % 2 == 0 ? "support-bot" : "analyst";
                var input = agent == "analyst" && daysAgo % 5 == 4 ? 9000 + 100 * u : 1200 + 300 * u + 100 * daysAgo;
                list.Add(new SessionUsage(
                    daysAgo, Users[u], agent, AgentModels[agent], input, 250 + 50 * daysAgo + 20 * u,
                    daysAgo % 3 == 0 ? 400 : 0, daysAgo % 4 == 0 ? 200 : 0));
            }
        }

        return list;
    }

    /// <summary>
    /// Supporting calls, embeddings and failures. History rows are written to the ledger store with their own day; the rows
    /// marked <see cref="LedgerUsage.ViaRecorder"/> go through <c>IModelCallUsageRecorder</c>, which stamps the system clock.
    /// </summary>
    public static IReadOnlyList<LedgerUsage> LedgerRows()
    {
        var rows = new List<LedgerUsage>();
        foreach (var daysAgo in new[] { 8, 6, 4, 2 })
        {
            rows.Add(new LedgerUsage(daysAgo, "u-ana", "support-bot", EmbeddingUsagePurpose.QueryExpansion, "aurora-small", 300, 80));
            rows.Add(new LedgerUsage(daysAgo, "u-ana", "support-bot", EmbeddingUsagePurpose.Reranking, "aurora-small", 900, 40));
        }

        rows.Add(new LedgerUsage(6, "u-ben", "support-bot", EmbeddingUsagePurpose.RagIngest, "aurora-embed", 12000, 0));
        rows.Add(new LedgerUsage(2, "u-ben", "support-bot", EmbeddingUsagePurpose.RagIngest, "aurora-embed", 18000, 0));
        rows.Add(new LedgerUsage(3, "u-caio", "analyst", EmbeddingUsagePurpose.ChatCompletion, "aurora-large", 2000, 150, Partial: true));
        // Today, through the recorder: a retrieval run with HyDE (query expansion) and a rerank, and a rerank whose provider
        // reported no token counts.
        rows.Add(new LedgerUsage(0, "u-ana", "support-bot", EmbeddingUsagePurpose.QueryExpansion, "aurora-small", 300, 80, ViaRecorder: true));
        rows.Add(new LedgerUsage(0, "u-ana", "support-bot", EmbeddingUsagePurpose.Reranking, "aurora-small", 900, 40, ViaRecorder: true));
        rows.Add(new LedgerUsage(0, "u-ana", "support-bot", EmbeddingUsagePurpose.Reranking, "aurora-small", 0, 0, Unavailable: true, ViaRecorder: true));
        return rows;
    }

    /// <summary>Writes the workload to the stores. Returns the instant that day 0 starts (UTC midnight of today).</summary>
    public static async Task SeedAsync(IServiceProvider provider, PriceTable table, DateTimeOffset today, CancellationToken ct)
    {
        var sessions = provider.GetRequiredService<IChatSessionStore>();
        var ledger = provider.GetRequiredService<IEmbeddingUsageStore>();
        var calculator = provider.GetRequiredService<ICostCalculator>();
        var embeddingPrices = provider.GetRequiredService<IEmbeddingPricingService>();
        var ids = new SequentialIdGenerator();

        foreach (var usage in Sessions())
        {
            var at = today.AddDays(-usage.DaysAgo).AddHours(9 + Array.IndexOf(Users, usage.User));
            var tokens = new TokenUsage(usage.Input, usage.Output, usage.CacheRead, usage.CacheWrite);
            var cost = calculator.Calculate(tokens, table.ToPricing(usage.Model));
            var sessionId = ids.NextGuid();
            var model = new ModelUsage(table.Provider, usage.Model, tokens, cost);
            await sessions.UpsertAsync(
                new ChatSession(sessionId, Tenant, at, usage.User)
                {
                    DefaultAgentId = new AgentId(AgentIds[usage.Agent]),
                    TotalUsage = tokens,
                    TotalCost = cost,
                    Currency = table.Currency,
                    ModelUsage = new Dictionary<string, ModelUsage> { [model.Key] = model }
                },
                ct);
            // The runtime writes a ledger row for every chat completion: the ledger is the fact the report is built from.
            // The session above only counts as one created session.
            await ledger.RecordAsync(
                new EmbeddingUsageRecord(
                    ids.NextGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, usage.Input + usage.Output, usage.User,
                    sessionId.ToString(), null, AgentIds[usage.Agent].ToString(), table.Provider, usage.Model, cost, table.Currency,
                    at, null, usage.Input, usage.Output, usage.CacheRead, usage.CacheWrite, Executor: "lari"),
                ct);
        }

        var recorder = provider.GetRequiredService<IModelCallUsageRecorder>();
        foreach (var row in LedgerRows())
        {
            if (row.ViaRecorder)
            {
                using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(
                    Tenant, row.User, null, ids.Next("run"), AgentIds[row.Agent].ToString(), table.Provider));
                UsageDetails? details = row.Unavailable ? null : new UsageDetails { InputTokenCount = row.Input, OutputTokenCount = row.Output };
                await recorder.RecordAsync(row.Purpose, table.Provider, row.Model, details, ct);
                continue;
            }

            decimal? cost;
            int tokens = row.Input + row.Output;
            if (row.Model == "aurora-embed")
            {
                var price = await embeddingPrices.GetPricingAsync(table.Provider, row.Model, ct);
                cost = price is null ? null : tokens * price.PricePer1M / 1_000_000m;
            }
            else
            {
                cost = calculator.Calculate(new TokenUsage(row.Input, row.Output), table.ToPricing(row.Model));
            }

            await ledger.RecordAsync(
                new EmbeddingUsageRecord(
                    ids.NextGuid(), Tenant, row.Purpose, tokens, row.User, null, ids.Next("run"), AgentIds[row.Agent].ToString(),
                    table.Provider, row.Model, cost, table.Currency, today.AddDays(-row.DaysAgo).AddHours(11), null,
                    row.Model == "aurora-embed" ? null : row.Input, row.Model == "aurora-embed" ? null : row.Output,
                    IsPartial: row.Partial, Executor: row.Purpose == EmbeddingUsagePurpose.ChatCompletion ? "lari" : null),
                ct);
        }
    }
}
