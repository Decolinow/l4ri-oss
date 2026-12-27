using Lari.AI.Persistence.PostgreSql.Conversations;
using Lari.AI.Persistence.PostgreSql.Retrieval;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Infrastructure;

/// <summary>Statements that address a row by its id also name the tenant (checked as text, no database).</summary>
public sealed class PostgresTenantPredicateTests
{
    [Fact]
    public void TheSessionUpdateNamesTheTenant()
        => Assert.EndsWith("WHERE id = $2 AND tenant_id = $3", PostgresChatSessionStore.UpdateSessionDataSql);

    [Fact]
    public void TheDuplicateDocumentLookupNamesTheTenant()
        => Assert.Contains("tenant_id = @tenant", PostgresRagCatalogStore.DuplicateContentSql);

    [Fact]
    public void RagDocumentSummaries_AreScopedToTheTenantAndLeaveTheTextInTheDatabase()
    {
        Assert.Contains("tenant_id = @tenant", PostgresRagCatalogStore.SummaryListSql);
        Assert.Contains("'{Content}', '\"\"'", PostgresRagCatalogStore.SummaryListSql);
        Assert.Contains("'{PreviousVersion,Content}', '\"\"'", PostgresRagCatalogStore.SummaryListSql);
    }
}
