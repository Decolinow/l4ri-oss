using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Tools.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// State that the restart journeys create through the stores of the running host and read back from a second host over
/// the same database: it covers the areas an administrator or the runtime writes that have no convenient HTTP route
/// (a claimed RAG document, a cleanup task with a failure, the managed integration catalog, memory governance, a lockout,
/// a background action, a budget).
/// </summary>
internal sealed class RestartJourneyData
{
    public const string Tenant = "default";
    private const int AbandonedCleanupAttempts = 20;

    private static readonly DateTimeOffset At = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly string _suffix = Guid.NewGuid().ToString("N")[..10];
    private Guid _collectionId;
    private Guid _documentId;
    private Guid _cleanupId;
    private Guid _apiToolId;
    private Guid _mcpServerId;
    private Guid _budgetId;
    private string _backgroundActionId = string.Empty;

    private string ToolName => $"journey_tool_{_suffix}";

    private string McpToolName => $"journey_mcp_{_suffix}";

    private string LockoutKey => $"{Tenant}:lockout-{_suffix}@example.test";

    /// <summary>Creates the background action only (the part both journeys share).</summary>
    public async Task SeedBackgroundActionAsync(IServiceProvider services, CancellationToken ct)
    {
        var runId = Guid.NewGuid();
        var callId = "call-" + _suffix;
        var action = new BackgroundAction(
            BackgroundActionId.New(), Tenant, "journey-user", Guid.NewGuid(), runId, callId, "send_email",
            ToolRisk.Write, BackgroundActionStatus.PendingApproval, At, DateTimeOffset.UtcNow.AddDays(7),$"{Tenant}|{runId:N}|{callId}")
        {
            AgentName = "Journey",
            SessionId = "session-journey",
            RequiresApproval = true,
            ArgumentsSummary = "to=journey@example.test",
        };

        var store = services.GetRequiredService<IBackgroundActionStore>();
        var (stored, created) = await store.CreateIfAbsentAsync(action, ct);
        Assert.True(created);
        _backgroundActionId = stored.Id.ToString();
    }

    public async Task AssertBackgroundActionAsync(IServiceProvider services, CancellationToken ct)
    {
        var store = services.GetRequiredService<IBackgroundActionStore>();
        var loaded = await store.GetAsync(Tenant, _backgroundActionId, ct);

        Assert.NotNull(loaded);
        Assert.Equal(BackgroundActionStatus.PendingApproval, loaded.Status);
        Assert.Equal("send_email", loaded.ToolName);
        Assert.Equal("to=journey@example.test", loaded.ArgumentsSummary);
    }

    public async Task SeedAsync(IServiceProvider services, CancellationToken ct)
    {
        await SeedBackgroundActionAsync(services, ct);

        var tenants = services.GetRequiredService<ITenantStore>();
        Assert.NotNull(await tenants.GetAsync(Tenant, ct));

        // A RAG collection with a document that a worker claimed and renewed.
        var catalog = services.GetRequiredService<Lari.AI.Persistence.PostgreSql.Retrieval.PostgresRagCatalogStore>();
        _collectionId = Guid.NewGuid();
        _documentId = Guid.NewGuid();
        await catalog.UpsertCollectionAsync(new RagCollectionRecord
        {
            Id = _collectionId,
            TenantId = Tenant,
            Name = $"journey-collection-{_suffix}",
            VectorStoreName = "in-memory",
            CreatedAt = At,
            UpdatedAt = At,
        }, ct);
        await catalog.UpsertDocumentAsync(new RagDocumentRecord(
            _documentId, Tenant, _collectionId, "Journey document", "Restart journey", ["journey"], 3, "journey.txt",
            "text/plain", "content", RagDocumentStatus.Processing, [], null, At, At), ct);
        var claimed = await catalog.TryClaimDocumentAsync(_documentId, Tenant, "worker-1", At, TimeSpan.FromMinutes(2), ct);
        Assert.NotNull(claimed);
        Assert.True(await catalog.RenewClaimAsync(_documentId, Tenant, "worker-1", At.AddMinutes(30), 7, ct));

        // A cleanup task with a recorded failure.
        var cleanup = services.GetRequiredService<IRagCleanupStore>();
        _cleanupId = Guid.NewGuid();
        await cleanup.EnqueueAsync(new RagCleanupTask
        {
            Id = _cleanupId,
            TenantId = Tenant,
            Kind = RagCleanupTaskKind.CollectionProvision,
            CollectionId = _collectionId,
            VectorStoreName = "vector",
            CreatedAt = At,
            UpdatedAt = At,
        }, ct);
        // The reconciler of a host that starts completes a cleanup task it can finish (this one belongs to a collection that exists)
        // but keeps a task that failed the maximum number of attempts (20) for an operator, so the journey seeds that state.
        for (var attempt = 0; attempt < AbandonedCleanupAttempts; attempt++)
        {
            await cleanup.RecordFailureAsync(_cleanupId, Tenant, "vector store unreachable", ct);
        }

        // An API tool and an MCP server with a tool.
        var integrations = services.GetRequiredService<IIntegrationCatalogStore>();
        _apiToolId = Guid.NewGuid();
        await integrations.UpsertApiToolAsync(new ApiToolRecord(
            _apiToolId, Tenant, "Journey API", ToolName, "A tool", "GET", "https://api.example.test/resource", null,
            "application/json", new Dictionary<string, string>(), [], true, ToolRisk.ReadOnly, false, [], [], 30, At, At), ct);
        _mcpServerId = Guid.NewGuid();
        await integrations.UpsertMcpServerAsync(new McpServerRecord(
            _mcpServerId, Tenant, $"journey-mcp-{_suffix}", "npx", string.Empty, null, true,
            [new ManagedMcpTool("journey", McpToolName, "An MCP tool", "{}", [], true, ToolRisk.ReadOnly, false, [], [])],
            "Ready", null, At, At, At), ct);

        // A memory policy and a memory audit entry.
        var policies = services.GetRequiredService<IMemoryPolicyStore>();
        await policies.UpsertAsync(new MemoryGovernancePolicy(
            Tenant, AgentId: null, IsEnabled: false, TimeSpan.FromDays(30), At, "journey-admin"), ct);
        var audit = services.GetRequiredService<IMemoryAuditStore>();
        await audit.RecordAsync(new MemoryAuditEntry(
            Guid.CreateVersion7(), Tenant, "journey-user", MemoryAuditAction.Write, Detail: "journey memory", At)
        {
            MemoryId = "memory-" + _suffix,
        }, ct);

        // A login lockout.
        await services.GetRequiredService<ILoginAttemptStore>()
            .SetAsync(LockoutKey, new LoginAttemptState(5, DateTimeOffset.UtcNow.AddHours(1)), ct);

        // A budget.
        _budgetId = Guid.NewGuid();
        await services.GetRequiredService<IBudgetStore>().UpsertAsync(new LariBudget(_budgetId, Tenant, Limit: 42), ct);
    }

    public async Task AssertAsync(IServiceProvider services, CancellationToken ct)
    {
        await AssertBackgroundActionAsync(services, ct);

        var catalog = services.GetRequiredService<Lari.AI.Persistence.PostgreSql.Retrieval.PostgresRagCatalogStore>();
        var collection = await catalog.GetCollectionAsync(_collectionId, Tenant, ct);
        Assert.NotNull(collection);
        var document = await catalog.GetDocumentAsync(_documentId, Tenant, ct);
        Assert.NotNull(document);
        Assert.Equal("worker-1", document.ClaimedBy);
        Assert.Equal(7, document.ChunksDone);
        Assert.Equal(RagDocumentStatus.Processing, document.Status);

        var task = Assert.Single(await services.GetRequiredService<IRagCleanupStore>().ListAsync(Tenant, 50, ct), t => t.Id == _cleanupId);
        Assert.Equal(AbandonedCleanupAttempts, task.Attempts);
        Assert.Equal("vector store unreachable", task.LastError);

        var integrations = services.GetRequiredService<IIntegrationCatalogStore>();
        Assert.NotNull(await integrations.GetApiToolAsync(_apiToolId, Tenant, ct));
        Assert.NotNull(await integrations.FindApiToolByExposedNameAsync(ToolName, Tenant, ct));
        Assert.Equal(_mcpServerId, (await integrations.FindMcpServerByToolNameAsync(McpToolName, Tenant, ct))?.Id);

        var policy = await services.GetRequiredService<IMemoryPolicyStore>().GetAsync(Tenant, ct);
        Assert.False(policy.IsEnabled);
        Assert.Equal(TimeSpan.FromDays(30), policy.RetentionPeriod);
        var entries = await services.GetRequiredService<IMemoryAuditStore>().ListAsync(Tenant, "journey-user", 50, ct);
        Assert.Contains(entries, e => e.MemoryId == "memory-" + _suffix && e.Action == MemoryAuditAction.Write);

        var lockout = await services.GetRequiredService<ILoginAttemptStore>().GetAsync(LockoutKey, ct);
        Assert.NotNull(lockout);
        Assert.Equal(5, lockout.FailureCount);
        Assert.NotNull(lockout.LockedUntil);

        var budget = await services.GetRequiredService<IBudgetStore>().GetAsync(_budgetId, Tenant, ct);
        Assert.NotNull(budget);
        Assert.Equal(42m, budget.Limit);
    }
}
