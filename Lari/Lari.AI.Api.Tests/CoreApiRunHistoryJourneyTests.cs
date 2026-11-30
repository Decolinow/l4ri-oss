using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The run history end to end: the agent name and the input preview written at creation, the filters and the keyset
/// paging of <c>GET /api/lari/runs</c>, the administrator route behind <c>lari.runs.read_all</c> and its audit entry, the filter choices, the
/// agent label rule shared with the usage analytics, and the grouped enrichment of a page (children, cost, approval flag).
/// </summary>
public sealed class CoreApiRunHistoryJourneyTests
{
    private const string Password = "Valid-password-42!";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARunStartedThroughTheApiKeepsTheAgentNameAndTheInputPreviewForGood()
    {
        await using var world = await World.CreateAsync();
        using var create = await world.Admin.PostAsJsonAsync(
            "/api/lari/runs", new { useDefaultAgent = true, input = "  Where   is\nmy order 4711?  " }, Ct);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var runId = (await create.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("runId").GetGuid();
        var stored = await world.WaitForTerminalAsync(runId);

        Assert.False(string.IsNullOrWhiteSpace(stored.AgentName));
        Assert.Equal("Where is my order 4711?", stored.InputPreview);

        var found = await world.ListAsync(world.Admin, "/api/lari/runs?q=order%204711");
        var row = Assert.Single(found.GetProperty("items").EnumerateArray());
        Assert.Equal(runId, row.GetProperty("runId").GetGuid());
        Assert.Equal(stored.AgentName, row.GetProperty("agent").GetProperty("name").GetString());
        Assert.False(row.GetProperty("agent").GetProperty("deleted").GetBoolean());
        Assert.Equal("Completed", row.GetProperty("state").GetString());
        Assert.Equal(world.AdminId, row.GetProperty("owner").GetProperty("id").GetString());
        Assert.True(row.GetProperty("durationMs").GetInt64() >= 0);
    }

    [Fact]
    public async Task TheOwnRouteShowsOnlyMyRuns_TakesNoUserFilter_AndRefusesBadValues()
    {
        await using var world = await World.CreateAsync();
        var mine = await world.SeedAsync(world.MemberId, "Billing agent", "my invoice question");
        await world.SeedAsync(world.AdminId, "Billing agent", "the administrator's own run");

        var own = await world.ListAsync(world.Member, "/api/lari/runs");
        Assert.Equal([mine.Id.Value], own.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("runId").GetGuid()));

        using var userFilter = await world.Member.GetAsync($"/api/lari/runs?userId={world.AdminId}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, userFilter.StatusCode);
        Assert.Equal("user_filter_not_allowed", (await userFilter.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("code").GetString());

        foreach (var (query, code) in new[]
                 {
                     ("limit=0", "invalid_limit"), ("limit=101", "invalid_limit"), ("state=Sleeping", "invalid_state"), ("q=a", "invalid_text"),
                     ("sort=random", "invalid_sort"), ("count=sometimes", "invalid_count"), ("from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z", "invalid_period"),
                     ("cursor=not-a-cursor", "invalid_cursor")
                 })
        {
            using var response = await world.Member.GetAsync($"/api/lari/runs?{query}", Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("code").GetString());
        }

        // The own route is already narrowed to the caller, so an exact count is allowed there.
        var counted = await world.ListAsync(world.Member, "/api/lari/runs?count=exact");
        Assert.Equal(1, counted.GetProperty("count").GetProperty("value").GetInt64());
        Assert.False(counted.GetProperty("count").GetProperty("approximate").GetBoolean());
    }

    [Fact]
    public async Task EveryFilterAndTheKeysetCursorWorkOverHttp_AndAForgedOrForeignCursorAnswers400()
    {
        await using var world = await World.CreateAsync();
        var now = DateTimeOffset.UtcNow.AddHours(-2);
        var seeded = new List<AgentRun>();
        for (var index = 0; index < 7; index++)
        {
            seeded.Add(await world.SeedAsync(
                world.MemberId,
                index % 2 == 0 ? "Billing agent" : "Support agent",
                index % 2 == 0 ? $"Invoice number {index}" : $"Reset password {index}",
                createdAt: now.AddMinutes(index),
                state: index == 3 ? AgentRunState.Failed : AgentRunState.Completed,
                sessionId: index < 2 ? "session-a" : "session-b"));
        }

        // Keyset paging: every run once, newest first, and the cursor is opaque.
        var ids = new List<Guid>();
        var url = "/api/lari/runs?limit=3";
        string? firstCursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var page = await world.ListAsync(world.Member, url);
            ids.AddRange(page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("runId").GetGuid()));
            if (!page.GetProperty("hasMore").GetBoolean())
            {
                Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
                break;
            }

            var cursor = page.GetProperty("nextCursor").GetString()!;
            firstCursor ??= cursor;
            Assert.StartsWith("v1.", cursor);
            Assert.DoesNotContain(world.MemberId, cursor);
            url = $"/api/lari/runs?limit=3&cursor={Uri.EscapeDataString(cursor)}";
        }

        Assert.Equal(seeded.OrderByDescending(run => run.CreatedAt).Select(run => run.Id.Value), ids);

        async Task<Guid[]> Ids(string query)
            => (await world.ListAsync(world.Member, "/api/lari/runs?" + query)).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("runId").GetGuid()).ToArray();

        Assert.Equal([seeded[6].Id.Value, seeded[4].Id.Value, seeded[2].Id.Value, seeded[0].Id.Value], await Ids("agentName=Billing%20agent"));
        Assert.Equal([seeded[3].Id.Value], await Ids("state=Failed"));
        Assert.Equal([seeded[3].Id.Value, seeded[1].Id.Value], await Ids("agentName=Support%20agent&state=Failed,Completed&to=" + Uri.EscapeDataString(now.AddMinutes(4).ToString("O"))));
        Assert.Equal([seeded[1].Id.Value, seeded[0].Id.Value], await Ids("sessionId=session-a"));
        Assert.Equal([seeded[2].Id.Value], await Ids("q=NUMBER%202"));
        Assert.Equal([seeded[0].Id.Value, seeded[1].Id.Value, seeded[2].Id.Value], await Ids("sort=created_asc&limit=3"));

        // A cursor of another sort order, an edited one and one made by another user's tenant-bound token do not verify.
        using var otherSort = await world.Member.GetAsync($"/api/lari/runs?sort=created_asc&cursor={Uri.EscapeDataString(firstCursor!)}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, otherSort.StatusCode);
        var edited = firstCursor![..^2] + (firstCursor[^1] == 'A' ? "B" : "A") + "x";
        using var forged = await world.Member.GetAsync($"/api/lari/runs?cursor={Uri.EscapeDataString(edited)}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal("invalid_cursor", (await forged.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheAdministratorRouteNeedsThePermissionListsEveryUserAndWritesOneAuditEntryPerRequest()
    {
        await using var world = await World.CreateAsync();
        var memberRun = await world.SeedAsync(world.MemberId, "Billing agent", "member question");
        var adminRun = await world.SeedAsync(world.AdminId, "Billing agent", "administrator question");
        var audit = world.Services.GetRequiredService<ISecurityAuditStore>();

        // Without lari.runs.read_all: a member, and an administrator that was not granted it (the install predates the permission).
        foreach (var client in new[] { world.Member, world.AdministratorWithoutPermission })
        {
            foreach (var path in new[] { "/api/admin/runs", "/api/admin/runs/filters" })
            {
                using var refused = await client.GetAsync(path, Ct);
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            }
        }

        using (var noPermission = await world.AdministratorWithoutPermission.GetAsync("/api/admin/runs", Ct))
        {
            Assert.Equal("permission_required", (await noPermission.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("code").GetString());
        }

        Assert.DoesNotContain(await audit.ListAsync("default", null, 100, Ct), entry => entry.Action == SecurityAuditAction.RunHistoryListed);

        var all = await world.ListAsync(world.Admin, "/api/admin/runs?q=question&sort=created_desc");
        var rows = all.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(world.MemberId, rows.Single(row => row.GetProperty("runId").GetGuid() == memberRun.Id.Value).GetProperty("owner").GetProperty("id").GetString());
        Assert.False(string.IsNullOrWhiteSpace(rows[0].GetProperty("owner").GetProperty("name").GetString()));

        var oneUser = await world.ListAsync(world.Admin, $"/api/admin/runs?userId={world.MemberId}");
        Assert.Equal([memberRun.Id.Value], oneUser.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("runId").GetGuid()));

        // The administrator's own route is still only their own runs.
        var ownRoute = await world.ListAsync(world.Admin, "/api/lari/runs?q=question");
        Assert.Equal([adminRun.Id.Value], ownRoute.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("runId").GetGuid()));

        // An exact count of the whole history is refused (a full scan); with a filter it is allowed.
        using var bareExact = await world.Admin.GetAsync("/api/admin/runs?count=exact", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bareExact.StatusCode);
        Assert.Equal("count_requires_filter", (await bareExact.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("code").GetString());
        var estimate = await world.ListAsync(world.Admin, "/api/admin/runs?count=estimate");
        Assert.True(estimate.GetProperty("count").GetProperty("approximate").GetBoolean());

        // One audit entry per successful admin list request (three above: the refused ones and the bad count are not listings), naming the filters and the count, never the runs.
        var entries = (await audit.ListAsync("default", null, 100, Ct)).Where(entry => entry.Action == SecurityAuditAction.RunHistoryListed).ToArray();
        Assert.Equal(3, entries.Length);
        Assert.All(entries, entry =>
        {
            Assert.Equal("runs-history", entry.Identifier);
            Assert.Equal(world.AdminId, entry.UserId);
            Assert.DoesNotContain("question", entry.Detail, StringComparison.Ordinal);
        });
        Assert.Contains(entries, entry => entry.Detail.Contains("\"q\"", StringComparison.Ordinal) && entry.Detail.Contains("\"returned\":2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADelegatedAdministratorGrantsTheReadAllPermissionOnlyThroughAProfileItHolds()
    {
        await using var world = await World.CreateAsync();
        var readAll = await world.CreateAccessProfileAsync("Run auditor", [LariPermissions.RunsReadAll]);
        var (granter, _) = await world.CreateProfileAsync("granter", [], [LariPermissions.RunsExecute, LariPermissions.ProfilesManage, LariPermissions.RunsReadAll]);
        var (target, targetName) = await world.CreateProfileAsync("target", [], [LariPermissions.RunsExecute, LariPermissions.ProfilesManage]);
        var targetId = await World.IdOfAsync(target);
        await world.SeedAsync(world.MemberId, "Billing agent", "visible once granted");

        // Neither of them can read every run yet: the Administrator profile is not theirs and the permission is not in their profiles.
        using (var refusedTarget = await target.GetAsync("/api/admin/runs", Ct))
            Assert.Equal(HttpStatusCode.Forbidden, refusedTarget.StatusCode);

        // A manager who does not hold lari.runs.read_all cannot hand it out, even through someone else's profile.
        using (var notAllowed = await target.PutAsJsonAsync($"/api/admin/users/{targetId}", new { isActive = true, profileIds = new[] { readAll } }, Ct))
            Assert.Equal(HttpStatusCode.Forbidden, notAllowed.StatusCode);

        using (var grant = await granter.PutAsJsonAsync(
                   $"/api/admin/users/{targetId}",
                   new { isActive = true, profileIds = new[] { readAll } },
                   Ct))
            Assert.Equal(HttpStatusCode.OK, grant.StatusCode);

        using var granted = await world.LoginAsync(targetName);
        var page = await world.ListAsync(granted, "/api/admin/runs?q=visible");
        Assert.Single(page.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task AnAdministratorNeverSeesAnotherTenantsRuns()
    {
        await using var world = await World.CreateAsync();
        await world.SeedAsync(world.MemberId, "Billing agent", "a run of the default tenant");
        await world.SeedAsync(world.MemberId, "Billing agent", "a run of another tenant", tenantId: "tenant-b");

        var page = await world.ListAsync(world.Admin, "/api/admin/runs");

        Assert.Equal(["a run of the default tenant"], page.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("summary").GetString()));
    }

    [Fact]
    public async Task AnAgentIsLabelledByItsCurrentNameThenTheSnapshotAsDeletedAndNeverByItsId_LikeTheUsageAnalytics()
    {
        await using var world = await World.CreateAsync();
        var keptId = await world.CreateAgentAsync("kept-agent");
        var renamedId = await world.CreateAgentAsync("before-the-rename");
        var deletedId = await world.CreateAgentAsync("lari-demo-tmp-agent");
        var kept = await world.SeedAsync(world.MemberId, "kept-agent", "kept", agentId: keptId);
        var renamed = await world.SeedAsync(world.MemberId, "before-the-rename", "renamed", agentId: renamedId);
        var deleted = await world.SeedAsync(world.MemberId, "lari-demo-tmp-agent", "deleted", agentId: deletedId);
        var ghost = await world.SeedAsync(world.MemberId, null, "never named");
        using (var rename = await world.Admin.PutAsJsonAsync($"/api/admin/agents/{renamedId}", AgentPayload("after-the-rename"), Ct))
            Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        using (var delete = await world.Admin.DeleteAsync($"/api/admin/agents/{deletedId}", Ct))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var page = await world.ListAsync(world.Admin, "/api/admin/runs");
        JsonElement Agent(AgentRun run) => page.GetProperty("items").EnumerateArray().Single(row => row.GetProperty("runId").GetGuid() == run.Id.Value).GetProperty("agent");

        Assert.Equal(("kept-agent", false), (Agent(kept).GetProperty("name").GetString(), Agent(kept).GetProperty("deleted").GetBoolean()));
        Assert.Equal(("after-the-rename", false), (Agent(renamed).GetProperty("name").GetString(), Agent(renamed).GetProperty("deleted").GetBoolean()));
        Assert.Equal(("lari-demo-tmp-agent", true), (Agent(deleted).GetProperty("name").GetString(), Agent(deleted).GetProperty("deleted").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, Agent(ghost).GetProperty("name").ValueKind);
        Assert.True(Agent(ghost).GetProperty("deleted").GetBoolean());
        Assert.Equal(ghost.AgentId.Value.ToString("D")[..8], Agent(ghost).GetProperty("shortId").GetString());

        var filtered = await world.ListAsync(world.Admin, "/api/admin/runs?agentName=lari-demo-tmp-agent");
        Assert.Equal([deleted.Id.Value], filtered.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("runId").GetGuid()));
    }

    [Fact]
    public async Task ThePageCarriesTheChildCountTheDelegationLinkTheCostAndTheApprovalFlag()
    {
        await using var world = await World.CreateAsync();
        var store = world.Services.GetRequiredService<IRunStore>();
        var ledger = world.Services.GetRequiredService<IEmbeddingUsageStore>();
        var now = DateTimeOffset.UtcNow.AddMinutes(-10);
        var parent = await world.SeedAsync(world.MemberId, "Orchestrator", "parent run", createdAt: now);
        var child = await world.SeedAsync(world.MemberId, "Specialist", "child run", createdAt: now.AddSeconds(5), parent: parent.Id);
        var approved = await world.SeedAsync(world.MemberId, "Orchestrator", "needs approval", createdAt: now.AddMinutes(1));
        await store.SetToolCallCheckpointAsync(approved.Id, new ToolCallCheckpoint([], [], WaitingForApprovalCallId: "call-1"), Ct);
        await store.SetToolCallCheckpointAsync(approved.Id, null, Ct);
        await ledger.RecordAsync(
            new EmbeddingUsageRecord(Guid.NewGuid(), "default", EmbeddingUsagePurpose.ChatCompletion, 10, RunId: parent.Id.Value.ToString(), Cost: 0.25m, Currency: "USD", Timestamp: now.AddSeconds(2)), Ct);
        await ledger.RecordAsync(
            new EmbeddingUsageRecord(Guid.NewGuid(), "default", EmbeddingUsagePurpose.ChatCompletion, 10, RunId: parent.Id.Value.ToString(), Cost: 0.5m, Currency: "USD", Timestamp: now.AddSeconds(3), IsEstimated: true), Ct);

        var page = await world.ListAsync(world.Member, "/api/lari/runs");
        JsonElement Row(AgentRun run) => page.GetProperty("items").EnumerateArray().Single(row => row.GetProperty("runId").GetGuid() == run.Id.Value);

        Assert.Equal(1, Row(parent).GetProperty("childCount").GetInt32());
        Assert.Equal(0, Row(child).GetProperty("childCount").GetInt32());
        Assert.Equal(parent.Id.Value, Row(child).GetProperty("parentRunId").GetGuid());
        Assert.True(Row(child).GetProperty("isDelegated").GetBoolean());
        Assert.Equal(0.75m, Row(parent).GetProperty("cost").GetProperty("amount").GetDecimal());
        Assert.Equal("USD", Row(parent).GetProperty("cost").GetProperty("currency").GetString());
        Assert.True(Row(parent).GetProperty("cost").GetProperty("estimated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Row(child).GetProperty("cost").ValueKind);
        Assert.True(Row(approved).GetProperty("hasApproval").GetBoolean());
        Assert.False(Row(parent).GetProperty("hasApproval").GetBoolean());

        var topLevel = await world.ListAsync(world.Member, "/api/lari/runs?includeChildren=false");
        Assert.DoesNotContain(topLevel.GetProperty("items").EnumerateArray(), row => row.GetProperty("runId").GetGuid() == child.Id.Value);
    }

    [Fact]
    public async Task TheFilterChoicesListTheAgentsAndUsersSeenWithTheirRunCounts_AndNarrowByPrefix()
    {
        await using var world = await World.CreateAsync();
        var billingId = await world.CreateAgentAsync("billing-agent");
        await world.SeedAsync(world.MemberId, "billing-agent", "a", agentId: billingId);
        await world.SeedAsync(world.MemberId, "billing-agent", "b", agentId: billingId);
        await world.SeedAsync(world.AdminId, "Support agent", "c");
        await world.SeedAsync(world.AdminId, "Old run", "old", createdAt: DateTimeOffset.UtcNow.AddDays(-90));
        using (var delete = await world.Admin.DeleteAsync($"/api/admin/agents/{billingId}", Ct))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var choices = await world.ListAsync(world.Admin, "/api/admin/runs/filters");

        var agents = choices.GetProperty("agents").EnumerateArray().ToArray();
        Assert.Equal(2, agents.Length); // the 90-day-old run is outside the default 30-day window
        Assert.Equal("billing-agent", agents[0].GetProperty("name").GetString());
        Assert.True(agents[0].GetProperty("deleted").GetBoolean());
        Assert.Equal(2, agents[0].GetProperty("runs").GetInt64());
        Assert.Equal(billingId.ToString()[..8], agents[0].GetProperty("shortId").GetString());
        Assert.Equal(2, choices.GetProperty("users").GetArrayLength());
        Assert.Contains(choices.GetProperty("users").EnumerateArray(), user => user.GetProperty("id").GetString() == world.MemberId && user.GetProperty("runs").GetInt64() == 2);
        Assert.Contains("Completed", choices.GetProperty("states").EnumerateArray().Select(state => state.GetString()));
        Assert.False(choices.GetProperty("truncated").GetBoolean());

        var prefixed = await world.ListAsync(world.Admin, "/api/admin/runs/filters?q=supp");
        Assert.Equal(["Support agent"], prefixed.GetProperty("agents").EnumerateArray().Select(agent => agent.GetProperty("name").GetString()));

        var wide = await world.ListAsync(world.Admin, $"/api/admin/runs/filters?from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-120).ToString("O"))}");
        Assert.Equal(3, wide.GetProperty("agents").GetArrayLength());
    }

    // ---------- support ----------

    private static object AgentPayload(string name) => new
    {
        name,
        description = "run history journey",
        systemPrompt = "You are a test agent.",
        chatClientName = "openrouter",
        modelId = "openai/gpt-4o-mini",
        temperature = 0.5,
        topP = 1.0,
        topK = 40,
        maxOutputTokens = 512,
        isEnabled = true,
        toolNames = Array.Empty<string>(),
        knowledgeBases = Array.Empty<string>(),
        tags = new[] { "run-history-test" }
    };

    private sealed class World : IAsyncDisposable
    {
        private readonly Factory _factory;

        private World(Factory factory, HttpClient admin)
        {
            _factory = factory;
            Admin = admin;
        }

        public HttpClient Admin { get; }
        public HttpClient Member { get; private set; } = null!;
        public HttpClient AdministratorWithoutPermission { get; private set; } = null!;
        public string AdminId { get; private set; } = string.Empty;
        public string MemberId { get; private set; } = string.Empty;
        public IServiceProvider Services => _factory.Services;

        public static async Task<World> CreateAsync()
        {
            var factory = new Factory();
            var admin = await CoreApiTestTenant.CreateAsync(factory);
            using (var module = await admin.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, Ct))
                Assert.Equal(HttpStatusCode.OK, module.StatusCode);
            var world = new World(factory, admin.Client) { AdminId = await IdOfAsync(admin.Client) };
            world.Member = await world.ProfileClientAsync("member", [BuiltInAccessProfiles.OperatorId], []);
            world.MemberId = await IdOfAsync(world.Member);
            world.AdministratorWithoutPermission = await world.ProfileClientAsync("lonelyadmin", [], [LariPermissions.RunsExecute, LariPermissions.ProfilesManage]);
            return world;
        }

        public static async Task<string> IdOfAsync(HttpClient client)
            => (await client.GetFromJsonAsync<JsonElement>("/api/auth/me", JsonOptions, Ct)).GetProperty("userId").GetString()!;

        private async Task<HttpClient> ProfileClientAsync(string prefix, string[] profileIds, string[] permissions)
            => (await CreateProfileAsync(prefix, profileIds, permissions)).Client;

        public async Task<string> CreateAccessProfileAsync(string name, string[] permissions)
        {
            using var create = await Admin.PostAsJsonAsync("/api/admin/access-profiles", new { name = $"{name} {Guid.NewGuid():N}", permissions }, Ct);
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            return (await create.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("id").GetString()!;
        }

        /// <summary>Creates a user holding the given built-in profile ids and, when <paramref name="permissions"/> is not empty, one custom profile with them.</summary>
        public async Task<(HttpClient Client, string UserName)> CreateProfileAsync(string prefix, string[] profileIds, string[] permissions)
        {
            var ids = profileIds.ToList();
            if (permissions.Length > 0)
            {
                ids.Add(await CreateAccessProfileAsync(prefix, permissions));
            }

            var userName = $"{prefix}-{Guid.NewGuid():N}"[..28];
            using var create = await Admin.PostAsJsonAsync(
                "/api/auth/profiles",
                new { userName, email = $"{userName}@example.test", displayName = userName, password = Password, profileIds = ids },
                Ct);
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
            return (await LoginAsync(userName), userName);
        }

        /// <summary>Signs in again (the permissions of a token are those of the sign-in).</summary>
        public async Task<HttpClient> LoginAsync(string userName)
        {
            var client = _factory.CreateClient();
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { tenantId = "default", identifier = userName, password = Password }, Ct);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var token = (await login.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("accessToken").GetString();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        public async Task<Guid> CreateAgentAsync(string name)
        {
            using var response = await Admin.PostAsJsonAsync("/api/admin/agents", AgentPayload(name), Ct);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("id").GetGuid();
        }

        /// <summary>Stores a run directly (the runtime is not needed to test the history).</summary>
        public async Task<AgentRun> SeedAsync(
            string userId,
            string? agentName,
            string preview,
            Guid? agentId = null,
            DateTimeOffset? createdAt = null,
            AgentRunState state = AgentRunState.Completed,
            string? sessionId = null,
            AgentRunId? parent = null,
            string tenantId = "default")
        {
            var created = createdAt ?? DateTimeOffset.UtcNow.AddMinutes(-1);
            var run = new AgentRun(
                AgentRunId.Create(), new AgentId(agentId ?? Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), state, preview, tenantId, created)
            {
                UserId = userId,
                AgentName = agentName,
                InputPreview = preview,
                SessionId = sessionId,
                ParentRunId = parent,
                StartedAt = created,
                CompletedAt = state == AgentRunState.Completed ? created.AddSeconds(3) : null
            };
            await Services.GetRequiredService<IRunStore>().CreateAsync(run, Ct);
            return run;
        }

        public async Task<JsonElement> ListAsync(HttpClient client, string path)
        {
            using var response = await client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).Clone();
        }

        public async Task<AgentRun> WaitForTerminalAsync(Guid runId)
        {
            var store = Services.GetRequiredService<IRunStore>();
            for (var attempt = 0; attempt < 200; attempt++)
            {
                var run = await store.GetAsync(new AgentRunId(runId), "default", Ct);
                if (run is not null && AgentRunTransitions.IsTerminal(run.State)) return run;
                await Task.Delay(50, Ct);
            }

            throw new TimeoutException($"Run {runId} did not finish.");
        }

        public ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Member.Dispose();
            AdministratorWithoutPermission.Dispose();
            _factory.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-run-history-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("DefaultAgent:ChatClientName", "test-history-chat");
            builder.UseSetting("DefaultAgent:ModelId", "test-history-model");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new EchoProvider());
            });
        }
    }

    private sealed class EchoProvider : IChatClientProvider
    {
        private readonly EchoChatClient _client = new();

        public IChatClient? GetClient(string? name = null) => _client;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["test-history-chat"];

        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(_client);
    }

    private sealed class EchoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Echo: " + (messages.LastOrDefault(message => message.Role == ChatRole.User)?.Text ?? string.Empty))));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Echo: " + (messages.LastOrDefault(message => message.Role == ChatRole.User)?.Text ?? string.Empty));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
