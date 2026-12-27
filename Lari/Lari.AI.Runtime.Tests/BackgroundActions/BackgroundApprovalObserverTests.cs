using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.BackgroundActions;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

public sealed class BackgroundApprovalObserverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Observer(bool fails = false) : IBackgroundApprovalObserver
    {
        public List<string> Told { get; } = [];

        public ValueTask OnRequestedAsync(BackgroundAction action, CancellationToken cancellationToken = default) => Note("requested", action);

        public ValueTask OnClosedAsync(BackgroundAction action, CancellationToken cancellationToken = default) => Note("closed", action);

        private ValueTask Note(string what, BackgroundAction action)
        {
            Told.Add($"{what}:{action.Status}");
            // As a provider's own timeout would.
            return fails ? throw new TaskCanceledException() : ValueTask.CompletedTask;
        }
    }

    private static (BackgroundHarness Harness, BackgroundActionService Service) Create(Observer observer)
    {
        var harness = new BackgroundHarness();
        harness.AddTool("send_email");
        harness.AddTool("lookup", ToolRisk.ReadOnly, requiresApproval: false);
        var notifier = new BackgroundActionNotifier(harness.Bus, harness.EventStore, harness.Audit, harness.Clock, approvalObservers: [observer]);
        return (harness, new BackgroundActionService(harness.Store, notifier, harness.Options, clock: harness.Clock));
    }

    private static async Task<BackgroundAction> RequestAsync(BackgroundHarness harness, BackgroundActionService service, string tool, Guid run)
        => (await service.RequestAsync(new BackgroundActionRequest(
            "acme", "ana", Guid.NewGuid(), null, run, null, null, "call-1", tool, "{}",
            harness.Registry.Tools[tool], null), Ct)).Action;

    [Fact]
    public async Task APendingAction_IsToldOnce_AndWithdrawnWhenDecided()
    {
        var observer = new Observer();
        var (harness, service) = Create(observer);
        var run = Guid.NewGuid();

        var action = await RequestAsync(harness, service, "send_email", run);
        await RequestAsync(harness, service, "send_email", run);
        await service.RejectAsync("acme", action.Id, "bia", "no", Ct);

        Assert.Equal(["requested:PendingApproval", "closed:Rejected"], observer.Told);
    }

    [Fact]
    public async Task AnActionThatNeedsNoDecision_TellsNobody()
    {
        var observer = new Observer();
        var (harness, service) = Create(observer);

        await RequestAsync(harness, service, "lookup", Guid.NewGuid());

        Assert.Empty(observer.Told);
    }

    [Fact]
    public async Task AFailingObserver_ChangesNothing()
    {
        var (harness, service) = Create(new Observer(fails: true));

        var action = await RequestAsync(harness, service, "send_email", Guid.NewGuid());
        var approved = await service.ApproveAsync("acme", action.Id, "bia", Ct);

        Assert.True(approved.IsOk);
    }
}
