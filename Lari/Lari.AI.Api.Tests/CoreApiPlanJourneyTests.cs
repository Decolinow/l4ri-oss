using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Runtime.Plans.InMemory;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The work plan routes through the real host: create, approve, pause, edit, redo and complete a plan. The planner is a fake and the
/// test plays the scheduler by writing to the store.
/// </summary>
public sealed class CoreApiPlanJourneyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task APlanIsCreatedApprovedEditedRedoneAndCompleted()
    {
        await using var factory = new Factory();
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        var store = factory.Services.GetRequiredService<IWorkPlanStore>();

        var created = await SendAsync(owner, HttpMethod.Post, "/api/lari/plans", new { goal = "Write the report" }, HttpStatusCode.Created);
        var id = created.GetProperty("plan").GetProperty("id").GetString()!;
        var route = $"/api/lari/plans/{id}";
        Assert.Equal("AwaitingApproval", PlanStatus(created));

        var stale = await SendAsync(owner, HttpMethod.Post, $"{route}/approve", new { version = 99 }, HttpStatusCode.Conflict);
        Assert.Equal(1, stale.GetProperty("currentVersion").GetInt64());
        var approved = await SendAsync(owner, HttpMethod.Post, $"{route}/approve", new { version = 1 });
        Assert.Equal("Running", PlanStatus(approved));
        Assert.Equal(["Ready", "Pending"], TaskStatuses(approved));

        Assert.Equal("Paused", PlanStatus(await SendAsync(owner, HttpMethod.Post, $"{route}/pause", new { mode = "drain" })));
        var resumed = await SendAsync(owner, HttpMethod.Post, $"{route}/resume", new { });
        Assert.Equal("Running", PlanStatus(resumed));
        var version = resumed.GetProperty("plan").GetProperty("version").GetInt64();

        var cycle = await SendAsync(owner, HttpMethod.Patch, route,
            new { expectedVersion = version, ops = new[] { new { op = "set_dependencies", taskId = "t1", dependsOn = new[] { "t2" } } } },
            HttpStatusCode.UnprocessableEntity);
        Assert.Contains(cycle.GetProperty("problems").EnumerateArray(), p => p.GetProperty("code").GetString() == "cycle");
        await SendAsync(owner, HttpMethod.Patch, route,
            new { expectedVersion = version, ops = new[] { new { op = "edit_task", taskId = "t2", title = "Review the report" } } });

        await ScheduleAsync(store, owner.TenantId, id, plan => Work(plan, "t1"));
        await ScheduleAsync(store, owner.TenantId, id, plan => Verdict(plan, "t1"));
        var redone = await SendAsync(owner, HttpMethod.Post, $"{route}/tasks/t1/retry", new { changes = new { instructions = "Write it shorter" } });
        Assert.Equal(["Ready", "Pending"], TaskStatuses(redone));

        await ScheduleAsync(store, owner.TenantId, id, plan => Work(plan, "t1"));
        await ScheduleAsync(store, owner.TenantId, id, plan => Verdict(plan, "t1"));
        await ScheduleAsync(store, owner.TenantId, id, plan => Work(plan, "t2"));
        var waiting = await SendAsync(owner, HttpMethod.Get, route, null);
        Assert.True(waiting.GetProperty("tasks")[1].GetProperty("canVerify").GetBoolean());
        await SendAsync(owner, HttpMethod.Post, $"{route}/tasks/t2/verify", new { decision = "approve" });

        await ScheduleAsync(store, owner.TenantId, id, plan => Verdict(plan, "t2"));
        await ScheduleAsync(store, owner.TenantId, id, plan => plan.BeginVerification(DateTimeOffset.UtcNow).Complete("Done.", DateTimeOffset.UtcNow));

        var done = await SendAsync(owner, HttpMethod.Get, route, null);
        Assert.Equal("Completed", PlanStatus(done));
        var kinds = (await SendAsync(owner, HttpMethod.Get, $"{route}/events", null)).EnumerateArray()
            .Select(e => e.GetProperty("kind").GetString()).ToList();
        Assert.Equal(["Approved", "Paused", "Resumed", "Edited", "TaskRetried", "TaskVerified"], kinds);

        await using var stranger = await CoreApiTestTenant.CreateAdditionalAsync(factory, owner);
        await SendAsync(stranger, HttpMethod.Get, route, null, HttpStatusCode.NotFound);
        await SendAsync(stranger, HttpMethod.Post, $"{route}/cancel", new { reason = "Not mine" }, HttpStatusCode.NotFound);
    }

    private static string? PlanStatus(JsonElement detail) => detail.GetProperty("plan").GetProperty("status").GetString();

    private static string?[] TaskStatuses(JsonElement detail)
        => [.. detail.GetProperty("tasks").EnumerateArray().Select(t => t.GetProperty("status").GetString())];

    private static async Task<JsonElement> SendAsync(
        CoreApiTestTenant tenant, HttpMethod method, string path, object? body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await tenant.Client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        if (text.Length == 0) return default;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    // What the scheduler would write.
    private static async Task ScheduleAsync(IWorkPlanStore store, string tenantId, string planId, Func<WorkPlan, WorkPlan> change)
    {
        var plan = (await store.GetAsync(tenantId, planId, Ct))!;
        Assert.NotNull(await store.TryUpdateAsync(change(plan), plan.Version, Ct));
    }

    private static WorkPlan Work(WorkPlan plan, string taskId)
    {
        var now = DateTimeOffset.UtcNow;
        var task = plan.FindTask(taskId)!.StartRun(Guid.CreateVersion7(), now).Report(new PlanTaskOutputs("Delivered.")).BeginVerification();
        return plan.WithTask(task, now);
    }

    private static WorkPlan Verdict(WorkPlan plan, string taskId)
    {
        var now = DateTimeOffset.UtcNow;
        var task = plan.FindTask(taskId)!.ApplyVerdict(PlanVerdict.Satisfied, [], plan.Limits.MaxAttemptsPerTask, now);
        return plan.WithTask(task, now).RefreshReadiness();
    }

    private sealed class FakePlanner(IWorkPlanStore store) : IPlanPlanner
    {
        public async ValueTask<WorkPlan> CreatePlanAsync(PlanRequest request, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            var plan = new WorkPlan(WorkPlan.NewId(), request.TenantId, request.OwnerUserId, "Report", request.Goal, Guid.NewGuid(), now)
            {
                Tasks =
                [
                    new PlanTask("t1", "Draft", "Write it", PlanAssignee.Human("editor")) { DoneWhen = [DoneCheck.Human("Read it")] },
                    new PlanTask("t2", "Review", "Review it", PlanAssignee.Human("editor"))
                    {
                        DependsOn = ["t1"],
                        DoneWhen = [DoneCheck.Human("Accept it")]
                    }
                ]
            };
            return await store.CreateAsync(plan.Submit(requiresApproval: true, now), cancellationToken);
        }
    }

    private sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-core-plan-api-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.ConfigureTestServices(services =>
            {
                services.AddLariPlanInMemoryStores();
                services.AddSingleton<IPlanPlanner, FakePlanner>();
                services.AddLariPlanHubEvents();
            });
        }
    }
}
