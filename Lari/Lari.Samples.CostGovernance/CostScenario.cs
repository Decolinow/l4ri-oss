using System.Globalization;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;
using Lari.AI.Core.Providers.Domain;

namespace Lari.Samples.CostGovernance;

/// <summary>What the scenario observed, for the smoke test and the JSON output.</summary>
public sealed record CostReport
{
    /// <summary>The analytics report of the ten-day window.</summary>
    public UsageAnalyticsReport Analytics { get; init; } = default!;

    /// <summary>The cost of the sessions by plain arithmetic on the price table.</summary>
    public decimal ExpectedSessionCost { get; init; }

    /// <summary>The tokens (input plus output) of the sessions.</summary>
    public long ExpectedSessionTokens { get; init; }

    /// <summary>Expected cost per ledger purpose that counts beside sessions, from the table.</summary>
    public IReadOnlyDictionary<string, decimal> ExpectedLedgerCost { get; init; } = new Dictionary<string, decimal>();

    /// <summary>Tokens per ledger purpose that counts beside sessions.</summary>
    public IReadOnlyDictionary<string, long> ExpectedLedgerTokens { get; init; } = new Dictionary<string, long>();

    /// <summary>The ledger rows as the store holds them.</summary>
    public IReadOnlyList<EmbeddingUsageRecord> Ledger { get; init; } = [];

    /// <summary>The event types of each budgeted run, in order.</summary>
    public IReadOnlyList<IReadOnlyList<string>> BudgetRuns { get; init; } = [];

    /// <summary>Whether the tenant currency budget reported an alert before it was exceeded, and then refused access.</summary>
    public (bool Alert, bool Exceeded, bool Refused) CurrencyBudget { get; init; }

    /// <summary>The what-if: cost before and after the price change, and the tokens before and after.</summary>
    public (decimal CostBefore, decimal CostAfter, long TokensBefore, long TokensAfter) WhatIf { get; init; }
}

/// <summary>The scripted run of the sample. Each step prints what it did and records what it saw.</summary>
public static class CostScenario
{
    private static string Money(decimal value) => value.ToString("F6", CultureInfo.InvariantCulture);

    /// <summary>Builds the host, seeds the workload and runs the steps.</summary>
    public static async Task<CostReport> RunAsync(PriceTable table, SampleConsole console, bool seedHistory, ChatOverride? chat, CancellationToken ct)
    {
        var scripted = new ScriptedChatClient("aurora-small", charactersPerToken: 4);
        scripted.WhenRequest(request => ScriptStep.Text("A short scripted answer."));
        var options = new SampleOptions { ChatClient = chat?.Client ?? scripted, ChatClientName = chat?.Name ?? SampleHostDefaults.ChatClientName };
        options.Configuration["EmbeddingPricing:Overrides:0:Provider"] = table.Provider;
        options.Configuration["EmbeddingPricing:Overrides:0:ModelName"] = table.Embeddings[0].Model;
        options.Configuration["EmbeddingPricing:Overrides:0:PricePer1M"] = table.Embeddings[0].PricePer1M.ToString(CultureInfo.InvariantCulture);
        options.Configuration["EmbeddingPricing:Overrides:0:Currency"] = table.Currency;
        var services = new ServiceCollection();
        // The sample's price table is the only price source: registered before the host so IPricingService sees it.
        services.AddSingleton<IPricingProvider>(new FilePricingProvider(table));
        services.AddLariSampleHost(options);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync();

        var report = new CostReport();
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);

        console.Step("Register pricing");
        var pricing = provider.GetRequiredService<IPricingService>();
        var priceRows = new List<IReadOnlyList<string>>();
        foreach (var row in table.Models)
        {
            var price = await pricing.GetPricingAsync(table.Provider, row.Model, ct);
            priceRows.Add([
                row.Model,
                Money(price!.PricePer1MInput), Money(price.PricePer1MOutput),
                price.PricePer1MCacheRead is { } read ? Money(read) : "-", price.PricePer1MCacheWrite is { } write ? Money(write) : "-",
                price.Tiers is { Count: > 0 } tiers ? $"from {tiers[0].MinimumPromptTokens} prompt tokens: {Money(tiers[0].PricePer1MInput)} / {Money(tiers[0].PricePer1MOutput)}" : "-"
            ]);
        }

        console.Table("pricing", ["Model", "Input/1M", "Output/1M", "CacheRead/1M", "CacheWrite/1M", "Tier"], priceRows);
        var embeddingPrice = await provider.GetRequiredService<IEmbeddingPricingService>().GetPricingAsync(table.Provider, table.Embeddings[0].Model, ct);
        console.Line($"Embedding model {table.Embeddings[0].Model}: {Money(embeddingPrice!.PricePer1M)} per 1M tokens.");
        var unknown = await pricing.GetPricingAsync(table.Provider, "unlisted-model", ct);
        console.Line($"A model that is not in the table has price: {(unknown is null ? "unknown (recorded as unpriced, never as zero)" : "known")}.");

        if (seedHistory)
        {
            console.Step("Run the scripted workload");
            await Workload.SeedAsync(provider, table, today, ct);
            var sessions = Workload.Sessions();
            var ledgerRows = Workload.LedgerRows();
            console.Line($"{sessions.Count} chat sessions (3 users, 2 agents, 10 days) and {ledgerRows.Count} further ledger rows:");
            console.Line(string.Join(", ", ledgerRows.GroupBy(r => r.Purpose).OrderBy(g => g.Key.ToString(), StringComparer.Ordinal)
                .Select(g => $"{g.Key} {g.Count()}")));
            console.Line("The runtime stamps usage with the system clock, so the nine earlier days are written to the stores with their own timestamps; today's supporting calls go through IModelCallUsageRecorder.");
        }

        console.Step("The usage report");
        var analytics = await provider.GetRequiredService<IUsageAnalyticsService>()
            .GetReportAsync(Workload.Tenant, today.AddDays(-9), today.AddDays(1), ct);
        var agentNames = Workload.AgentIds.ToDictionary(pair => pair.Value.ToString(), pair => pair.Key, StringComparer.OrdinalIgnoreCase);
        console.Table("daily", ["Day", "Sessions", "Tokens", "Cost"],
            analytics.DailyBuckets.OrderBy(b => b.Date).Select(b => (IReadOnlyList<string>)
                [$"D-{DateOnly.FromDateTime(today.UtcDateTime).DayNumber - b.Date.DayNumber}", b.SessionCount.ToString(CultureInfo.InvariantCulture),
                    b.TotalTokens.ToString(CultureInfo.InvariantCulture), Money(b.TotalCost)]).ToList());
        console.Table("by_agent", ["Agent", "Sessions", "Tokens", "Cost"],
            analytics.ByAgent.OrderBy(a => a.AgentId, StringComparer.Ordinal).Select(a => (IReadOnlyList<string>)
                [agentNames.GetValueOrDefault(a.AgentId ?? string.Empty, a.AgentId ?? "-"), a.SessionCount.ToString(CultureInfo.InvariantCulture),
                    a.TotalTokens.ToString(CultureInfo.InvariantCulture), Money(a.TotalCost)]).ToList());
        console.Table("by_user", ["User", "Sessions", "Tokens", "Cost"],
            analytics.ByUser.OrderBy(u => u.UserId, StringComparer.Ordinal).Select(u => (IReadOnlyList<string>)
                [u.UserId ?? "-", u.SessionCount.ToString(CultureInfo.InvariantCulture), u.TotalTokens.ToString(CultureInfo.InvariantCulture), Money(u.TotalCost)]).ToList());
        console.Table("by_model", ["Model", "Tokens", "Cost"],
            analytics.ByModel.OrderBy(m => m.ModelId, StringComparer.Ordinal).Select(m => (IReadOnlyList<string>)
                [m.ModelId, m.TotalTokens.ToString(CultureInfo.InvariantCulture), Money(m.TotalCost)]).ToList());
        console.Table("supporting_by_purpose", ["Purpose", "Tokens", "Cost", "Unavailable calls"],
            analytics.EmbeddingByPurpose.OrderBy(e => e.Purpose, StringComparer.Ordinal).Select(e => (IReadOnlyList<string>)
                [e.Purpose, e.Tokens.ToString(CultureInfo.InvariantCulture), Money(e.Cost), e.UnavailableCalls.ToString(CultureInfo.InvariantCulture)]).ToList());
        console.Table("by_execution", ["Executor", "Provider", "Model", "Records", "Tokens", "Cost", "Unpriced"],
            analytics.ByExecution.OrderBy(e => e.Model, StringComparer.Ordinal).ThenBy(e => e.AgentId, StringComparer.Ordinal).Select(e => (IReadOnlyList<string>)
                [e.Executor, e.Provider ?? "-", e.Model ?? "-", e.Records.ToString(CultureInfo.InvariantCulture), e.Tokens.ToString(CultureInfo.InvariantCulture),
                    Money(e.Cost), e.UnpricedRecords.ToString(CultureInfo.InvariantCulture)]).ToList());
        console.Line($"Sessions {analytics.SessionCount}, tokens {analytics.TotalTokens}, cost {Money(analytics.TotalCost)} {analytics.Currency}.");

        var expectedSessions = Workload.Sessions().Sum(s => table.ExpectedCost(s.Model, s.Input, s.Output, s.CacheRead, s.CacheWrite));
        var expectedTokens = Workload.Sessions().Sum(s => (long)s.Input + s.Output);
        var ledger = await provider.GetRequiredService<IEmbeddingUsageStore>().ListAsync(Workload.Tenant, limit: 10_000, cancellationToken: ct);
        var expectedLedgerCost = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var expectedLedgerTokens = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in Workload.LedgerRows())
        {
            var key = row.Purpose.ToString();
            var cost = row.Unavailable ? 0m
                : row.Model == "aurora-embed" ? (row.Input + row.Output) * table.Embeddings[0].PricePer1M / 1_000_000m
                : table.ExpectedCost(row.Model, row.Input, row.Output);
            expectedLedgerCost[key] = expectedLedgerCost.GetValueOrDefault(key) + cost;
            expectedLedgerTokens[key] = expectedLedgerTokens.GetValueOrDefault(key) + row.Input + row.Output;
        }

        var expectedBesideCost = expectedLedgerCost.Values.Sum();
        var expectedBesideTokens = expectedLedgerTokens.Values.Sum();
        console.Line($"From the table: chat completions cost {Money(expectedSessions)} ({expectedTokens} tokens), supporting calls and embeddings {Money(expectedBesideCost)} ({expectedBesideTokens} tokens).");
        console.Line($"Report total {Money(analytics.TotalCost)}, expected {Money(expectedSessions + expectedBesideCost)}; equal to the cent: {Math.Round(analytics.TotalCost, 2) == Math.Round(expectedSessions + expectedBesideCost, 2)}; tokens equal: {analytics.TotalTokens == expectedTokens + expectedBesideTokens}.");
        console.Line($"Unavailable-usage calls are kept as rows with unknown cost: {ledger.Count(r => r.UsageUnavailable)} row(s), cost {(ledger.First(r => r.UsageUnavailable).Cost is null ? "unknown" : "0")}.");
        console.Line($"Partial-usage rows (a failed run, last reported counts): {ledger.Count(r => r.IsPartial)}, tokens {ledger.Where(r => r.IsPartial).Sum(r => r.Tokens)} (a lower bound).");
        console.Line($"Chat completions of a session in the ledger: {ledger.Count(r => r.Purpose == EmbeddingUsagePurpose.ChatCompletion && r.SessionId is not null)}; the ledger rows are the usage, the sessions only the session count.");

        report = report with
        {
            Analytics = analytics,
            ExpectedSessionCost = expectedSessions,
            ExpectedSessionTokens = expectedTokens,
            ExpectedLedgerCost = expectedLedgerCost,
            ExpectedLedgerTokens = expectedLedgerTokens,
            Ledger = ledger.ToArray()
        };

        console.Step("Budgets");
        var budgets = provider.GetRequiredService<IBudgetStore>();
        var budgetService = provider.GetRequiredService<IBudgetService>();
        var currencyBudgetId = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
        await budgets.UpsertAsync(new LariBudget(currencyBudgetId, Workload.Tenant, null, BudgetLimitType.Currency, 1000m, BudgetPeriod.Lifetime, 0.8m, true, table.Currency), ct);
        var used = (await budgetService.GetStatusAsync(Workload.Tenant, null, null, ct)).CurrentUsage;
        var limit = Math.Ceiling(used / 0.9m * 100m) / 100m;
        await budgets.UpsertAsync(new LariBudget(currencyBudgetId, Workload.Tenant, null, BudgetLimitType.Currency, limit, BudgetPeriod.Lifetime, 0.8m, true, table.Currency), ct);
        var status = await budgetService.GetStatusAsync(Workload.Tenant, null, null, ct);
        console.Line($"Tenant currency budget (lifetime): usage is {status.UsagePercentage:P0} of the limit, alert {status.IsAlert}, exceeded {status.IsExceeded}.");
        var alert = status.IsAlert;
        // One more expensive call pushes the tenant over the limit: budgets are summed from the ledger, in the period of the call.
        await provider.GetRequiredService<IEmbeddingUsageStore>().RecordAsync(
            new EmbeddingUsageRecord(
                Guid.Parse("00000000-0000-0000-0000-0000000000c1"), Workload.Tenant, EmbeddingUsagePurpose.ChatCompletion, 2, "u-ben",
                null, null, Workload.AgentIds["analyst"].ToString(), table.Provider, "aurora-large", limit, table.Currency,
                DateTimeOffset.UtcNow.AddMinutes(-1), null, 1, 1), ct);
        // The budget service caches the usage snapshot of a tenant for a short time; usage written outside the runtime
        // (as this sample does) needs the cache dropped before the next check.
        ((Lari.AI.Runtime.Billing.Application.BudgetService)budgetService).InvalidateUsage(Workload.Tenant);
        status = await budgetService.GetStatusAsync(Workload.Tenant, null, null, ct);
        var refused = false;
        try
        {
            await budgetService.ValidateAccessAsync(Workload.Tenant, null, null, ct);
        }
        catch (LariException exception) when (exception.Category == LariErrorCategory.BudgetExceeded)
        {
            refused = true;
        }

        console.Line($"After one more expensive call: exceeded {status.IsExceeded}; a new run is refused: {refused}.");
        await budgets.UpsertAsync(new LariBudget(currencyBudgetId, Workload.Tenant, null, BudgetLimitType.Currency, 1_000_000m, BudgetPeriod.Lifetime, 0.8m, false, table.Currency), ct);

        var runs = await MonthlyUserTokenBudgetAsync(provider, console, chat?.Name ?? SampleHostDefaults.ChatClientName, () => scripted.Requests.Count, ct);
        report = report with { BudgetRuns = runs, CurrencyBudget = (alert, status.IsExceeded, refused) };

        console.Step("What if a price changes?");
        var changed = table.WithOutputPrice("aurora-large", 10.00m);
        var tokenTotals = Workload.Sessions().Sum(s => (long)s.Input + s.Output);
        var before = Workload.Sessions().Sum(s => table.ExpectedCost(s.Model, s.Input, s.Output, s.CacheRead, s.CacheWrite));
        var after = Workload.Sessions().Sum(s => changed.ExpectedCost(s.Model, s.Input, s.Output, s.CacheRead, s.CacheWrite));
        var tokensAfter = Workload.Sessions().Sum(s => (long)s.Input + s.Output);
        console.Line($"aurora-large output price {Money(table.Row("aurora-large").PricePer1MOutput)} -> {Money(10.00m)} per 1M (the tier moves with it).");
        console.Line($"Sessions: cost {Money(before)} -> {Money(after)} (delta {Money(after - before)}), tokens {tokenTotals} -> {tokensAfter}.");
        console.Line("Each ledger row keeps the cost it was written with, so a new table prices later calls only; this what-if is a calculation, not a rewrite of old rows.");
        report = report with { WhatIf = (before, after, tokenTotals, tokensAfter) };

        console.Result("report", new { sessions = analytics.SessionCount, cost = analytics.TotalCost, expected = expectedSessions });
        return report;
    }

    private static async Task<IReadOnlyList<IReadOnlyList<string>>> MonthlyUserTokenBudgetAsync(
        ServiceProvider provider, SampleConsole console, string chatClientName, Func<int> modelCalls, CancellationToken ct)
    {
        const string user = "u-dora";
        var budgets = provider.GetRequiredService<IBudgetStore>();
        var budgetService = provider.GetRequiredService<IBudgetService>();
        await budgets.UpsertAsync(
            new LariBudget(Guid.Parse("00000000-0000-0000-0000-0000000000b2"), Workload.Tenant, user, BudgetLimitType.Tokens, 160m,
                BudgetPeriod.Monthly, 0.6m, true, "USD", MaxTokensTotal: 160), ct);
        var agent = AgentDefinitions.CreateDefault(
            name: "budgeted", description: "Answers briefly.", systemPrompt: "Be brief.", tools: [],
            chatClientName: chatClientName, modelId: "aurora-small", tenantId: Workload.Tenant)
            // The budget check before a call counts the output the agent may produce; without a limit that is thousands of tokens.
            with { MaxOutputTokens = 40 };
        await provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, ct);
        var runtime = provider.GetRequiredService<IAgentRuntime>();
        var runs = new List<IReadOnlyList<string>>();
        for (var attempt = 1; attempt <= 40; attempt++)
        {
            var types = new List<string>();
            var prior = (await budgetService.GetStatusAsync(Workload.Tenant, user, agent.Id.Value.ToString(), ct)).CurrentUsage;
            try
            {
                await foreach (var evt in runtime.RunAsync(
                    new AgentRunRequest(agent.Id, "Say something short.") { TenantId = Workload.Tenant, UserId = user }, ct))
                {
                    if (evt.Type is AgentRunEventType.BudgetAlert or AgentRunEventType.BudgetExceeded or AgentRunEventType.RunCompleted)
                    {
                        types.Add(evt.Type.ToString());
                    }
                }
            }
            catch (LariException exception) when (exception.Category == LariErrorCategory.BudgetExceeded)
            {
                // The runtime ends a refused run with this exception after its BudgetExceeded event.
            }

            runs.Add(types);
            if (types.Contains(nameof(AgentRunEventType.BudgetExceeded), StringComparer.Ordinal))
            {
                break;
            }

            // The session totals are updated in the background; wait until this run is counted before the next one.
            for (var wait = 0; wait < 300; wait++)
            {
                var now = (await budgetService.GetStatusAsync(Workload.Tenant, user, agent.Id.Value.ToString(), ct)).CurrentUsage;
                if (now > prior)
                {
                    break;
                }

                await Task.Delay(10, ct);
            }
        }

        var crossing = runs[^1];
        console.Line($"The run that crossed the limit: {string.Join(", ", crossing)} (the alert comes first).");
        var callsBefore = modelCalls();
        var refusedEvents = new List<string>();
        try
        {
            await foreach (var evt in runtime.RunAsync(
                new AgentRunRequest(agent.Id, "One more.") { TenantId = Workload.Tenant, UserId = user }, ct))
            {
                refusedEvents.Add(evt.Type.ToString());
            }
        }
        catch (LariException exception) when (exception.Category == LariErrorCategory.BudgetExceeded)
        {
            // Expected: the refused run ends with this exception after its event.
        }

        runs.Add(refusedEvents.Where(e => e is nameof(AgentRunEventType.BudgetAlert) or nameof(AgentRunEventType.BudgetExceeded) or nameof(AgentRunEventType.RunCompleted)).ToList());
        console.Line($"The next run: {string.Join(", ", runs[^1])}; model calls made by it: {modelCalls() - callsBefore}.");
        return runs;
    }
}

/// <summary>A chat client and the name agents reach it under (real mode).</summary>
public sealed record ChatOverride(Microsoft.Extensions.AI.IChatClient Client, string Name);
