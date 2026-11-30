using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>
/// Bounds against abuse: the requesting user must still be active when the action runs, the queued and running actions of one user
/// and one tenant are capped, one tenant cannot hold every executor slot, and a decision reason has a length limit.
/// </summary>
public class BackgroundActionAbuseBoundsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BackgroundHarness Harness(Action<BackgroundActionOptions>? configure = null)
    {
        var harness = new BackgroundHarness(configure);
        harness.AddTool("send_email");
        harness.AddTool("lookup", ToolRisk.ReadOnly, requiresApproval: false);
        return harness;
    }

    private static BackgroundActionExecutor ExecutorWith(BackgroundHarness h, IUserAccessStore? users, ITenantMembershipStore? memberships = null)
        => new(h.Store, h.Notifier, h.Options, h.Pipeline, h.Registry, h.Agents, new Lari.AI.Runtime.Identity.Authorization.DefaultAgentAccessPolicy(),
            h.Tenants.Object, h.Budgets.Object, h.Encryption, h.Clock, null, users, memberships);

    // --- 2. the requesting user is still active -------------------------------------------------------------------------------

    [Fact]
    public async Task AUserDeactivatedAfterTheRequest_FailsTheActionWithUserInactive_EvenWhenTheToolNeedsNoPermission()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        h.UserActive = false;

        await ExecutorWith(h, h.Users.Object).ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Equal("user_inactive", done.ErrorCode);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));
    }

    [Fact]
    public async Task AUserWhoNoLongerExists_FailsTheAction()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        var users = new Mock<IUserAccessStore>();
        users.Setup(u => u.GetByIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<UserAccessAccount?>(null));

        await ExecutorWith(h, users.Object).ProcessAvailableAsync(Ct);

        Assert.Equal("user_inactive", (await h.ReloadAsync(action)).ErrorCode);
    }

    [Fact]
    public async Task AUserWhoseMembershipEnded_FailsTheAction_AndAnActiveMemberRuns()
    {
        var h = Harness();
        var memberships = new InMemoryTenantMembershipStore();
        var action = await h.RequestApprovedAsync();
        var executor = ExecutorWith(h, h.Users.Object, memberships);

        // No membership at all: the user does not belong to the tenant.
        await executor.ProcessAvailableAsync(Ct);
        Assert.Equal("user_inactive", (await h.ReloadAsync(action)).ErrorCode);

        var second = await h.RequestApprovedAsync();
        await memberships.UpsertAsync(
            new TenantMembership(BackgroundHarness.User, BackgroundHarness.Tenant, [], [], IsActive: true, BackgroundHarness.Start, BackgroundHarness.Start), Ct);
        await executor.ProcessAvailableAsync(Ct);
        Assert.Equal(BackgroundActionStatus.Succeeded, (await h.ReloadAsync(second)).Status);
    }

    // --- 3. caps and fairness -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TooManyQueuedActionsOfOneUser_AreRefused_AndAnotherUserIsUnaffected()
    {
        var h = Harness(o => o.MaxActivePerUser = 2);
        await h.RequestAsync("lookup", """{"to":"1"}""");
        await h.RequestAsync("lookup", """{"to":"2"}""");

        var refused = await Assert.ThrowsAsync<BackgroundActionRefusedException>(() => h.RequestAsync("lookup", """{"to":"3"}"""));
        Assert.Contains("queued or running", refused.Message);

        Assert.True((await h.RequestAsync("lookup", """{"to":"4"}""", user: "user-2")).Created);

        // Once the executor ran them the user may queue again.
        await h.Executor.ProcessAvailableAsync(Ct);
        Assert.True((await h.RequestAsync("lookup", """{"to":"5"}""")).Created);
    }

    [Fact]
    public async Task TooManyActiveActionsOfOneTenant_AreRefusedAcrossUsers_AndAnotherTenantIsUnaffected()
    {
        var h = Harness(o => { o.MaxActivePerUser = 10; o.MaxActivePerTenant = 3; });
        await h.RequestAsync("lookup", user: "a");
        await h.RequestAsync("lookup", user: "b");
        await h.RequestAsync("lookup", user: "c");

        var refused = await Assert.ThrowsAsync<BackgroundActionRefusedException>(() => h.RequestAsync("lookup", user: "d"));
        Assert.Contains("tenant", refused.Message);

        Assert.True((await h.RequestAsync("lookup", user: "d", tenant: "tenant-2")).Created);
    }

    [Fact]
    public async Task ActionsWaitingForApproval_DoNotCountAsActive_ButApprovedOnesDo()
    {
        var h = Harness(o => o.MaxActivePerUser = 1);
        var (pending, _) = await h.RequestAsync();
        await h.RequestAsync();

        await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "approver-1", Ct);

        await Assert.ThrowsAsync<BackgroundActionRefusedException>(() => h.RequestAsync());
    }

    [Fact]
    public void TheNewCapsAreValidated_AndReadFromConfiguration()
    {
        Assert.Throws<InvalidOperationException>(() => new BackgroundActionOptions { MaxActivePerUser = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new BackgroundActionOptions { MaxActivePerTenant = 201 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new BackgroundActionOptions { MaxConcurrencyPerTenant = 0 }.Validate());

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Runtime:BackgroundActions:MaxActivePerUser"] = "7",
            ["Lari:Runtime:BackgroundActions:MaxActivePerTenant"] = "70",
            ["Lari:Runtime:BackgroundActions:MaxConcurrencyPerTenant"] = "3"
        }).Build();
        var options = BackgroundActionOptions.FromConfiguration(configuration);
        Assert.Equal(7, options.MaxActivePerUser);
        Assert.Equal(70, options.MaxActivePerTenant);
        Assert.Equal(3, options.MaxConcurrencyPerTenant);
    }

    [Fact]
    public async Task FairOrdering_InterleavesTenants_SoAQuietTenantIsNotBehindANoisyOne()
    {
        var h = Harness(o => { o.MaxActivePerUser = 50; o.MaxActivePerTenant = 50; });
        for (var index = 0; index < 4; index++)
        {
            await h.RequestAsync("lookup", $$"""{"to":"noisy-{{index}}"}""", tenant: "noisy");
            h.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        await h.RequestAsync("lookup", """{"to":"quiet"}""", tenant: "quiet");
        h.Clock.Advance(TimeSpan.FromSeconds(1));

        var claimable = await h.Store.ListClaimableAsync(h.Clock.GetUtcNow(), 100, Ct);
        var ordered = BackgroundActionExecutor.OrderFairly(claimable);

        // The store is oldest-first, so the quiet tenant's action is last; fair ordering moves it to the second place.
        Assert.Equal("quiet", claimable[^1].TenantId);
        Assert.Equal(["noisy", "quiet"], ordered.Take(2).Select(action => action.TenantId));
        Assert.Equal(5, ordered.Count);
    }

    [Fact]
    public async Task OneTenant_CannotHoldMoreThanItsShareOfSlots_SoAnotherTenantStillRuns()
    {
        var h = Harness(o => { o.MaxConcurrency = 2; o.MaxConcurrencyPerTenant = 1; o.MaxActivePerUser = 50; o.MaxActivePerTenant = 50; });
        var release = new TaskCompletionSource();
        var running = 0;
        var maxNoisy = 0;
        var quietRan = new TaskCompletionSource();
        var noisyStarted = new TaskCompletionSource();
        h.Invoker.Handlers["lookup"] = async (context, token) =>
        {
            if (context.TenantId == "quiet")
            {
                quietRan.TrySetResult();
            }
            else
            {
                maxNoisy = Math.Max(maxNoisy, Interlocked.Increment(ref running));
                noisyStarted.TrySetResult();
                await release.Task.WaitAsync(token);
                Interlocked.Decrement(ref running);
            }

            return new ToolInvocationResult(context.ToolUseId, "done") { ToolName = context.ToolName };
        };
        for (var index = 0; index < 3; index++)
        {
            await h.RequestAsync("lookup", $$"""{"to":"n{{index}}"}""", tenant: "noisy");
        }

        await h.RequestAsync("lookup", """{"to":"q"}""", tenant: "quiet");

        var pass = h.Executor.ProcessAvailableAsync(Ct);
        await quietRan.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        release.SetResult();
        await pass;

        Assert.Equal(1, maxNoisy);
        Assert.Equal(4, h.Invoker.CountFor("lookup"));
    }

    [Fact]
    public async Task TheHostedLoop_SkipsATenantAtItsLimit_AndStillRunsAnotherTenantsAction()
    {
        var h = Harness(o => { o.MaxConcurrency = 2; o.MaxConcurrencyPerTenant = 1; o.MaxActivePerUser = 50; o.MaxActivePerTenant = 50; });
        var release = new TaskCompletionSource();
        var running = 0;
        var maxNoisy = 0;
        var quietRan = new TaskCompletionSource();
        var noisyStarted = new TaskCompletionSource();
        h.Invoker.Handlers["lookup"] = async (context, token) =>
        {
            if (context.TenantId == "quiet")
            {
                quietRan.TrySetResult();
            }
            else
            {
                maxNoisy = Math.Max(maxNoisy, Interlocked.Increment(ref running));
                noisyStarted.TrySetResult();
                await release.Task.WaitAsync(token);
                Interlocked.Decrement(ref running);
            }

            return new ToolInvocationResult(context.ToolUseId, "done") { ToolName = context.ToolName };
        };
        var noisy = new List<BackgroundAction>();
        for (var index = 0; index < 3; index++)
        {
            noisy.Add((await h.RequestAsync("lookup", $$"""{"to":"n{{index}}"}""", tenant: "noisy")).Action);
            h.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        var (quiet, _) = await h.RequestAsync("lookup", """{"to":"q"}""", tenant: "quiet");

        await h.Executor.StartAsync(Ct);
        try
        {
            // Two slots, but the noisy tenant may hold only one of them: the quiet tenant's action runs while noisy ones wait.
            await quietRan.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            // The quiet action can run before the first noisy one is claimed: wait for a noisy one to be running, and give
            // the loop a few polls in which a second noisy action would start if the per-tenant limit let it.
            await noisyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await Task.Delay(400, Ct);
            Assert.Equal(1, maxNoisy);
            release.SetResult();

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var statuses = new List<BackgroundActionStatus>();
                foreach (var action in noisy.Append(quiet))
                {
                    statuses.Add((await h.ReloadAsync(action)).Status);
                }

                if (statuses.All(status => status == BackgroundActionStatus.Succeeded))
                {
                    break;
                }

                await Task.Delay(50, Ct);
            }
        }
        finally
        {
            await h.Executor.StopAsync(CancellationToken.None);
        }

        foreach (var action in noisy.Append(quiet))
        {
            Assert.Equal(BackgroundActionStatus.Succeeded, (await h.ReloadAsync(action)).Status);
        }

        Assert.Equal(1, maxNoisy);
    }

    // --- 7. decision reason length --------------------------------------------------------------------------------------------

    [Fact]
    public async Task ADenyOrCancelReasonLongerThan500Characters_IsRefused_And500IsAccepted()
    {
        var h = Harness();
        var (first, _) = await h.RequestAsync();
        var (second, _) = await h.RequestAsync();
        var tooLong = new string('x', BackgroundActionService.MaxDecisionReasonLength + 1);

        await Assert.ThrowsAsync<ArgumentException>(() => h.Service.RejectAsync(BackgroundHarness.Tenant, first.Id, "approver-1", tooLong, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => h.Service.CancelAsync(BackgroundHarness.Tenant, first.Id, "approver-1", tooLong, Ct));

        Assert.True((await h.Service.RejectAsync(BackgroundHarness.Tenant, first.Id, "approver-1", new string('x', 500), Ct)).IsOk);
        Assert.True((await h.Service.CancelAsync(BackgroundHarness.Tenant, second.Id, "approver-1", new string('y', 500), Ct)).IsOk);
    }
}
