using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.PostgreSql.Runs;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Infrastructure;

/// <summary>
/// The SQL of the PostgreSQL run search, checked as text and parameters (no database): every statement is led by the tenant, every value is
/// a parameter and the keyset predicate follows the sort. The live behaviour is covered by the shared run store contract suite.
/// </summary>
public sealed class PostgresRunSearchTests
{
    private static readonly DateTimeOffset At = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ADefaultQueryFiltersOnTheTenantOnly()
    {
        var (where, parameters) = PostgresRunSearch.Where(new RunSearchQuery("tenant-a"));

        Assert.Equal("tenant_id = @tenant", where);
        Assert.Equal(["tenant"], parameters.Select(parameter => parameter.Name));
    }

    [Fact]
    public void EverySetFilterBecomesAConditionWithAParameter_AndNoValueIsWrittenIntoTheSql()
    {
        var agent = Guid.NewGuid();
        var (where, parameters) = PostgresRunSearch.Where(new RunSearchQuery("tenant-a")
        {
            OwnerUserId = "u",
            AgentId = agent,
            AgentName = "Billing'; DROP TABLE x;--",
            States = [AgentRunState.Failed],
            CreatedFrom = At,
            CreatedTo = At.AddDays(1),
            Text = "100%",
            SessionId = "s",
            Provider = "p",
            Model = "m",
            BrandId = "b",
            IncludeChildren = false
        });

        foreach (var expected in new[]
                 {
                     "data->>'UserId' = @owner", "data->'AgentId'->>'Value' = @agent", "data->>'AgentName' = @agentName", "state = ANY(@states)",
                     "created_at >= @from", "created_at < @to", "data->>'InputPreview' ILIKE @text ESCAPE '\\'", "data->>'SessionId' = @session",
                     "data->>'ResolvedChatClientName' = @provider", "data->>'ResolvedModelId' = @model", "data->>'BrandId' = @brand", "data->>'ParentRunId' IS NULL"
                 })
        {
            Assert.Contains(expected, where);
        }

        Assert.DoesNotContain("DROP", where);
        Assert.Equal(agent.ToString("D"), parameters.Single(parameter => parameter.Name == "agent").Value);
        Assert.Equal("%100\\%%", parameters.Single(parameter => parameter.Name == "text").Value);
        Assert.Equal(["Failed"], (string[])parameters.Single(parameter => parameter.Name == "states").Value);
    }

    [Fact]
    public void TheLikeTextEscapesItsWildcards()
        => Assert.Equal("a\\%b\\_c\\\\d", PostgresRunSearch.EscapeLike("a%b_c\\d"));

    [Fact]
    public void ACreatedPageOrdersByTheColumnsAndTheKeysetFollowsTheDirection()
    {
        var id = Guid.NewGuid();
        var desc = PostgresRunSearch.Page(
            new RunSearchQuery("t") { Cursor = new RunSearchCursor(RunSearchSort.CreatedDesc, At.UtcTicks, id) }, 51);
        var asc = PostgresRunSearch.Page(
            new RunSearchQuery("t") { Sort = RunSearchSort.CreatedAsc, Cursor = new RunSearchCursor(RunSearchSort.CreatedAsc, At.UtcTicks, id) }, 51);
        var first = PostgresRunSearch.Page(new RunSearchQuery("t"), 51);

        Assert.Contains("AND (created_at < @cat OR (created_at = @cat AND id < @cid)) ORDER BY created_at DESC, id DESC LIMIT @take", desc.Sql);
        Assert.Contains("AND (created_at > @cat OR (created_at = @cat AND id > @cid)) ORDER BY created_at ASC, id ASC LIMIT @take", asc.Sql);
        Assert.DoesNotContain("@cat", first.Sql);
        Assert.Equal(51, desc.Parameters.Single(parameter => parameter.Name == "take").Value);
        Assert.Equal(new DateTime(At.UtcTicks, DateTimeKind.Utc), desc.Parameters.Single(parameter => parameter.Name == "cat").Value);
    }

    [Fact]
    public void ADurationPageComputesTheDurationInASubqueryAndKeysetsOnIt()
    {
        var first = PostgresRunSearch.Page(new RunSearchQuery("t") { Sort = RunSearchSort.DurationDesc }, 11);
        var next = PostgresRunSearch.Page(
            new RunSearchQuery("t") { Sort = RunSearchSort.DurationDesc, Cursor = new RunSearchCursor(RunSearchSort.DurationDesc, At.UtcTicks, Guid.NewGuid(), 600_000_000) }, 11);
        var none = PostgresRunSearch.Page(
            new RunSearchQuery("t") { Sort = RunSearchSort.DurationDesc, Cursor = new RunSearchCursor(RunSearchSort.DurationDesc, At.UtcTicks, Guid.NewGuid(), -1) }, 11);

        Assert.Contains(PostgresRunSearch.DurationSql + " AS dur", first.Sql);
        Assert.EndsWith("ORDER BY dur DESC, created_at DESC, id DESC LIMIT @take", first.Sql);
        Assert.DoesNotContain("@cdur", first.Sql);
        Assert.Contains("WHERE (dur < @cdur OR (dur = @cdur AND (created_at < @cat OR (created_at = @cat AND id < @cid))))", next.Sql);
        Assert.Equal(60_000_000L, next.Parameters.Single(parameter => parameter.Name == "cdur").Value); // ticks to microseconds
        Assert.Equal(-1L, none.Parameters.Single(parameter => parameter.Name == "cdur").Value);
    }

    [Fact]
    public void TheStoredJsonHasTheNamesAndNestedValuesTheExpressionsAndIndexesReadFrom()
    {
        // The options of PostgresStoreBase: no converters, so AgentId and AgentRunId are objects with a "Value" and dates are ISO 8601 text.
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.General) { AllowOutOfOrderMetadataProperties = true };
        var parent = AgentRunId.Create();
        var run = new AgentRun(
            AgentRunId.Create(), new Lari.AI.Core.Agents.Domain.AgentId(Guid.NewGuid()), new Lari.AI.Core.Agents.Domain.AgentVersionId(Guid.NewGuid()),
            AgentRunState.Completed, "input", "t", At)
        {
            UserId = "u", AgentName = "Billing", InputPreview = "Invoice", SessionId = "s", ParentRunId = parent, ResolvedChatClientName = "p", ResolvedModelId = "m",
            StartedAt = At.AddSeconds(1), CompletedAt = At.AddSeconds(31)
        };

        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(run, options));
        var root = json.RootElement;

        Assert.Equal(run.AgentId.Value.ToString("D"), root.GetProperty("AgentId").GetProperty("Value").GetString());
        Assert.Equal(parent.Value.ToString("D"), root.GetProperty("ParentRunId").GetProperty("Value").GetString());
        Assert.Equal("u", root.GetProperty("UserId").GetString());
        Assert.Equal("Billing", root.GetProperty("AgentName").GetString());
        Assert.Equal("Invoice", root.GetProperty("InputPreview").GetString());
        Assert.Equal("s", root.GetProperty("SessionId").GetString());
        Assert.Equal("p", root.GetProperty("ResolvedChatClientName").GetString());
        Assert.Equal("m", root.GetProperty("ResolvedModelId").GetString());
        Assert.Equal(At.AddSeconds(31), DateTimeOffset.Parse(root.GetProperty("CompletedAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(At.AddSeconds(1), DateTimeOffset.Parse(root.GetProperty("StartedAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture));

        // A top-level run that has not ended stores nulls, which ->> reads as SQL NULL (the IS NULL conditions rely on it).
        using var open = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
            run with { ParentRunId = null, CompletedAt = null }, options));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, open.RootElement.GetProperty("ParentRunId").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, open.RootElement.GetProperty("CompletedAt").ValueKind);

        // The round trip through the same options keeps every field the history reads.
        var back = System.Text.Json.JsonSerializer.Deserialize<AgentRun>(System.Text.Json.JsonSerializer.Serialize(run, options), options)!;
        Assert.Equal((run.AgentName, run.InputPreview, run.ParentRunId, run.HadApproval), (back.AgentName, back.InputPreview, back.ParentRunId, back.HadApproval));
    }

    [Fact]
    public void TheFilterChoicesApplyThePrefixToTheAgentsAndTheOwnerIdsToTheOwners()
    {
        var query = new RunFilterChoicesQuery("t") { CreatedFrom = At, AgentNamePrefix = "bi%", OwnerUserIds = ["u1"] };

        var agents = PostgresRunSearch.Choices(query, agents: true, 100);
        var owners = PostgresRunSearch.Choices(query, agents: false, 100);

        Assert.Contains("data->'AgentId'->>'Value' AS grp, max(data->>'AgentName') AS name", agents.Sql);
        Assert.Contains("data->>'AgentName' ILIKE @prefix ESCAPE '\\'", agents.Sql);
        Assert.DoesNotContain("@owners", agents.Sql);
        Assert.Equal("bi\\%%", agents.Parameters.Single(parameter => parameter.Name == "prefix").Value);
        Assert.Contains("data->>'UserId' = ANY(@owners)", owners.Sql);
        Assert.Contains("data->>'UserId' <> ''", owners.Sql);
        Assert.DoesNotContain("@prefix", owners.Sql);
        Assert.EndsWith("GROUP BY 1 ORDER BY runs DESC, grp LIMIT @take", agents.Sql);
        Assert.Equal(101, agents.Parameters.Single(parameter => parameter.Name == "take").Value);
    }

    [Fact]
    public void TheLedgerCostStatementReadsTheWindowThenTheRunsOfPricedRows()
    {
        var sql = Lari.AI.Persistence.PostgreSql.Billing.PostgresEmbeddingUsageStore.RunCostSql;

        Assert.Contains("WHERE tenant_id = @tenant AND recorded_at >= @since AND recorded_at <= @until AND data->>'RunId' = ANY(@runs) AND data->>'Cost' IS NOT NULL", sql);
        Assert.Contains("sum((data->>'Cost')::numeric)", sql);
        Assert.Contains("bool_or(COALESCE((data->>'IsEstimated')::boolean, false))", sql);
        Assert.EndsWith("GROUP BY 1, 2", sql);
    }

    [Fact]
    public void TheLedgerBrandSumIsTheTenantSumNarrowedToTheBrand()
    {
        var tenantSum = Lari.AI.Persistence.PostgreSql.Billing.PostgresEmbeddingUsageStore.SumSql;
        var brandSum = Lari.AI.Persistence.PostgreSql.Billing.PostgresEmbeddingUsageStore.SumByBrandSql;

        Assert.Contains("data->>'BrandId' = @brand", brandSum);
        Assert.DoesNotContain("@brand", tenantSum);
        Assert.Equal(tenantSum, brandSum.Replace(" AND data->>'BrandId' = @brand", string.Empty));
        Assert.Contains("(data->>'Purpose')::int <> @generationUnpriced", brandSum);
        Assert.EndsWith("GROUP BY 1, 2, 3", brandSum);
    }

    [Fact]
    public void TheCountIsBoundedAndTheChildCountIsOneGroupedQuery()
    {
        var count = PostgresRunSearch.Count(new RunSearchQuery("t") { OwnerUserId = "u" }, 10_000);
        var children = PostgresRunSearch.ChildCounts("t", [AgentRunId.Create(), AgentRunId.Create()]);

        Assert.StartsWith("SELECT count(*) FROM (SELECT 1 FROM lari_agent_runs WHERE tenant_id = @tenant", count.Sql);
        Assert.EndsWith("LIMIT @cap) AS capped", count.Sql);
        Assert.Contains("GROUP BY 1", children.Sql);
        Assert.Equal(2, ((string[])children.Parameters.Single(parameter => parameter.Name == "parents").Value).Length);
    }
}
