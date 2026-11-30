using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs;

/// <summary>The one label rule shared by the run history and the usage analytics, and the per-run ledger cost the run history shows.</summary>
public sealed class AgentLabelResolverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheLabelUsesTheCurrentNameThenTheSnapshotAsDeleted_AndIsKindWhenTheRegistryFails()
    {
        var live = Guid.NewGuid();
        var gone = Guid.NewGuid();
        var broken = Guid.NewGuid();
        var registry = new Mock<IAgentRegistry>();
        registry.Setup(r => r.GetAsync(new AgentId(live), "t", It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentDefinitions.CreateDefault("Current name", "d", "p"));
        registry.Setup(r => r.GetAsync(new AgentId(gone), "t", It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentDefinition?)null);
        registry.Setup(r => r.GetAsync(new AgentId(broken), "t", It.IsAny<AgentVersionId?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));
        var nameless = Guid.NewGuid();

        var labels = await AgentLabelResolver.ResolveAsync(
            registry.Object,
            "t",
            [
                new(live.ToString(), "Old snapshot"), new(gone.ToString(), " Snapshot "), new(nameless.ToString(), null),
                new(broken.ToString(), "Kept"), new("not-a-guid", "Plain")
            ],
            Ct);

        Assert.Equal(("Current name", false), labels[live.ToString()]);
        Assert.Equal(("Snapshot", true), labels[gone.ToString()]);
        Assert.Equal(((string?)null, true), labels[nameless.ToString()]);
        Assert.Equal(("Kept", false), labels[broken.ToString()]);
        Assert.Equal(("Plain", false), labels["not-a-guid"]);

        var withoutRegistry = await AgentLabelResolver.ResolveAsync(null, "t", [new(gone.ToString(), "Snapshot")], Ct);
        Assert.Equal(("Snapshot", false), withoutRegistry[gone.ToString()]);
    }

    [Fact]
    public async Task TheLedgerSumsThePricedRowsOfEachRunPerCurrency_InsideTheWindowAndTheTenantOnly()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var at = DateTimeOffset.UtcNow;
        var run = Guid.NewGuid().ToString();
        EmbeddingUsageRecord Row(string tenant, string? runId, decimal? cost, string? currency = "USD", bool estimated = false, double minutes = 0)
            => new(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 10, RunId: runId, Cost: cost, Currency: currency, Timestamp: at.AddMinutes(minutes), IsEstimated: estimated);

        await ledger.RecordAsync(Row("t", run, 0.25m), Ct);
        await ledger.RecordAsync(Row("t", run, 0.5m, estimated: true), Ct);
        await ledger.RecordAsync(Row("t", run, null), Ct);                       // unpriced: adds nothing
        await ledger.RecordAsync(Row("t", run, 1m, "EUR"), Ct);                  // another currency: its own entry
        await ledger.RecordAsync(Row("t", run, 9m, minutes: 120), Ct);           // outside the window
        await ledger.RecordAsync(Row("other", run, 7m), Ct);                      // another tenant
        await ledger.RecordAsync(Row("t", Guid.NewGuid().ToString(), 3m), Ct);   // another run

        var sums = await ledger.SumCostByRunAsync("t", [run, "no-such-run"], at.AddMinutes(-1), at.AddMinutes(5), Ct);

        Assert.Equal(2, sums.Count);
        var usd = Assert.Single(sums, sum => sum.Currency == "USD");
        Assert.Equal((run, 0.75m, true), (usd.RunId, usd.Cost, usd.Estimated));
        Assert.Equal(1m, Assert.Single(sums, sum => sum.Currency == "EUR").Cost);
        Assert.Empty(await ledger.SumCostByRunAsync("t", [], at.AddMinutes(-1), at.AddMinutes(5), Ct));
    }
}
