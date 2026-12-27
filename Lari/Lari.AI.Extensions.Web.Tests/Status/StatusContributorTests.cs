using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Extensions.Web.Status;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

public sealed class StatusContributorTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StatusContext Context(string tenant = "default", StatusThresholds? thresholds = null)
        => new(tenant, Now, thresholds ?? new StatusThresholds());

    private static T Data<T>(StatusSection section) where T : class
        => Assert.IsType<T>(section.Data);

    // ----- approvals

    private static AgentRun WaitingRun(string tenant, string callId)
        => new(AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.WaitingForApproval,
            "input", tenant, Now)
        {
            UserId = "u",
            ToolCallCheckpoint = new ToolCallCheckpoint([new ToolCallCheckpointEntry(callId, "Tool", "{}")], [], WaitingForApprovalCallId: callId)
        };

    private static BackgroundAction Action(string tenant, BackgroundActionStatus status)
    {
        var run = Guid.NewGuid();
        var call = "call-" + Guid.NewGuid().ToString("N");
        return new BackgroundAction(
            BackgroundActionId.New(), tenant, "u", Guid.NewGuid(), run, call, "send_email", ToolRisk.Write, status, Now, Now.AddDays(7),
            $"{tenant}|{run:N}|{call}");
    }

    [Fact]
    public async Task Approvals_CountsPendingRunsAndTheOpenBackgroundActionsOfTheTenant()
    {
        var runs = new InMemoryRunStore();
        var actions = new InMemoryBackgroundActionStore();
        await runs.CreateAsync(WaitingRun("default", "call-1"), Ct);
        await runs.CreateAsync(WaitingRun("default", "call-2"), Ct);
        await runs.CreateAsync(WaitingRun("other", "call-3"), Ct);
        await actions.CreateIfAbsentAsync(Action("default", BackgroundActionStatus.PendingApproval), Ct);
        await actions.CreateIfAbsentAsync(Action("default", BackgroundActionStatus.PendingApproval), Ct);
        await actions.CreateIfAbsentAsync(Action("default", BackgroundActionStatus.Approved), Ct);
        await actions.CreateIfAbsentAsync(Action("default", BackgroundActionStatus.Running), Ct);
        await actions.CreateIfAbsentAsync(Action("default", BackgroundActionStatus.Succeeded), Ct);
        await actions.CreateIfAbsentAsync(Action("other", BackgroundActionStatus.PendingApproval), Ct);

        var contributor = new ApprovalsStatusContributor(Services(runs, actions));
        var section = await contributor.CollectAsync(Context(), Ct);

        Assert.Equal(new SystemStatusApprovals(2, 2, 1, 1), Data<SystemStatusApprovals>(section));
        Assert.Equal(StatusScope.Tenant, contributor.Scope);
    }

    [Fact]
    public async Task Approvals_AHostWithoutABackgroundActionStoreMakesTheSectionUnavailableNotTheWholeAnswer()
    {
        await using var provider = StatusTestHost.Build([], more: services =>
        {
            var store = services.Single(descriptor => descriptor.ServiceType == typeof(Lari.AI.Core.BackgroundActions.Ports.IBackgroundActionStore));
            services.Remove(store);
        });
        var service = provider.GetRequiredService<SystemStatusService>();

        var report = await service.GetAsync("default", includeHost: false, Ct);

        Assert.Null(report.Approvals);
        Assert.Contains(report.Unavailable, item => item.Key == "approvals");
    }

    private static IServiceProvider Services(InMemoryRunStore runs, InMemoryBackgroundActionStore actions)
    {
        var services = new ServiceCollection();
        services.AddSingleton<Lari.AI.Core.Runs.Ports.IRunStore>(runs);
        services.AddSingleton<Lari.AI.Core.BackgroundActions.Ports.IBackgroundActionStore>(actions);
        return services.BuildServiceProvider();
    }

    // ----- retention

    [Fact]
    public async Task Retention_ShowsTheRowsAModuleReports()
    {
        var rows = Data<List<SystemStatusRetentionRow>>(await new RetentionStatusContributor(
            modules: [new ModuleRetention()]).CollectAsync(Context(), Ct));

        var row = Assert.Single(rows);
        Assert.Equal("module-rows", row.Key);
        Assert.Equal((long)TimeSpan.FromDays(30).TotalSeconds, row.Seconds);
    }

    private sealed class ModuleRetention : Lari.AI.Core.Status.Ports.IRetentionSettingSource
    {
        public IEnumerable<Lari.AI.Core.Status.Ports.RetentionSetting> RetentionSettings =>
            [new("module-rows", "Module rows", TimeSpan.FromDays(30), "fixed")];
    }

    [Fact]
    public async Task Retention_EachRowEqualsItsOptionsInstance_AndAChangedOptionChangesTheRow()
    {
        var tools = new RuntimeToolRetentionOptions(TimeSpan.FromHours(24), TimeSpan.FromHours(6));
        var chat = new ChatInputOptions { LargeInputRetention = TimeSpan.FromDays(10) };
        var steps = new RunStepStoreCleanupOptions { Enabled = true, Retention = TimeSpan.FromDays(3) };
        var background = new BackgroundActionOptions { PendingExpiry = TimeSpan.FromDays(2), ResultRetention = TimeSpan.FromDays(14) };

        var rows = Data<List<SystemStatusRetentionRow>>(await new RetentionStatusContributor(
            tools, new RunArtifactCleanupOptions(tools.UploadRetention), chat, steps, background).CollectAsync(Context(), Ct))
            .ToDictionary(row => row.Key);

        Assert.Equal(86_400, rows["upload-files"].Seconds);
        Assert.Equal("Runtime:Tools:UploadRetentionHours", rows["upload-files"].Source);
        Assert.Equal(21_600, rows["tool-output"].Seconds);
        Assert.Equal(86_400, rows["run-artifacts"].Seconds);
        Assert.Equal(864_000, rows["large-input"].Seconds);
        Assert.Equal(259_200, rows["run-steps"].Seconds);
        Assert.Equal(172_800, rows["background-pending-expiry"].Seconds);
        Assert.Equal(1_209_600, rows["background-result"].Seconds);

        // A changed option changes its row.
        var changed = Data<List<SystemStatusRetentionRow>>(await new RetentionStatusContributor(
            tools with { OutputRetention = TimeSpan.FromHours(48) }, null, null, null, null).CollectAsync(Context(), Ct));
        Assert.Equal(172_800, changed.Single(row => row.Key == "tool-output").Seconds);
    }

    [Fact]
    public async Task Retention_ASettingThatIsOffHasNoSeconds_AndMissingOptionsAddNoRow()
    {
        var steps = new RunStepStoreCleanupOptions { Enabled = false };

        var rows = Data<List<SystemStatusRetentionRow>>(await new RetentionStatusContributor(
            null, null, null, steps, null).CollectAsync(Context(), Ct));

        var row = Assert.Single(rows);
        Assert.Equal("run-steps", row.Key);
        Assert.Null(row.Seconds);
    }

    // ----- limits and extraction

    [Fact]
    public async Task Limits_AreTheOnesInForce()
    {
        var limits = new RuntimeLimits(
            MaxIterations: 40, MaxToolCalls: 200, MaxDelegationDepth: 3, MaxParallelToolCalls: 4,
            MaxExecutionDuration: TimeSpan.FromMinutes(30), MaxIndividualToolDuration: TimeSpan.FromMinutes(5),
            ModelStreamIdleTimeout: TimeSpan.FromSeconds(120));
        var rate = new Lari.AI.Extensions.Web.LariRateLimitingOptions { Enabled = false, RunsPermitPerMinute = 60, AuthPermitPerMinute = 20 };

        var data = Data<SystemStatusLimits>(await new LimitsStatusContributor(limits, rate).CollectAsync(Context(), Ct));

        Assert.Equal(new SystemStatusLimits(false, 60, 20, 40, 200, 3, 4, 1800, 300, 120), data);
    }

    [Fact]
    public async Task Limits_ADurationOfZeroMeansNoLimit()
    {
        var data = Data<SystemStatusLimits>(await new LimitsStatusContributor(new RuntimeLimits(MaxExecutionDuration: TimeSpan.Zero), null).CollectAsync(Context(), Ct));

        Assert.Equal(0, data.MaxExecutionDurationSeconds);
        Assert.True(data.RateLimitingEnabled);
        Assert.Equal(30, data.RunsPermitPerMinute);
    }

    [Fact]
    public async Task Extraction_IsTheRegisteredOptions()
    {
        var options = new EntityExtractionOptions { BatchSize = 6, MaxEntitiesPerChunk = 5, MinChunkCharacters = 100, MinMentions = 3 };

        var data = Data<SystemStatusExtraction>(await new ExtractionStatusContributor(options).CollectAsync(Context(), Ct));

        Assert.Equal(new SystemStatusExtraction(6, 5, 100, 3), data);
    }

    // ----- backup

    private sealed class FixedBackupSource(BackupObservation observation) : IBackupStatusSource
    {
        public ValueTask<BackupObservation> ObserveAsync(CancellationToken cancellationToken) => ValueTask.FromResult(observation);
    }

    [Theory]
    [InlineData(6, "ok")]
    [InlineData(24, "ok")]
    [InlineData(25, "amber")]
    [InlineData(168, "amber")]
    [InlineData(169, "red")]
    public async Task Backup_SeverityFollowsTheThresholds(int ageHours, string expected)
    {
        var source = new FixedBackupSource(new BackupObservation(true, Now.AddHours(-ageHours), 7));

        var section = await new BackupStatusContributor(source).CollectAsync(Context(), Ct);

        var data = Data<SystemStatusBackup>(section);
        Assert.Equal(expected, data.Severity);
        Assert.Equal(ageHours, data.AgeHours);
        Assert.Equal(7, data.FileCount);
        Assert.True(data.Monitored);
    }

    [Fact]
    public async Task Backup_NotMonitoredAndNoDumpYetHaveNoSeverity()
    {
        var notMonitored = Data<SystemStatusBackup>(await new BackupStatusContributor(
            new FixedBackupSource(new BackupObservation(false, null, 0))).CollectAsync(Context(), Ct));
        Assert.False(notMonitored.Monitored);
        Assert.Equal("unknown", notMonitored.Severity);

        var empty = Data<SystemStatusBackup>(await new BackupStatusContributor(
            new FixedBackupSource(new BackupObservation(true, null, 0))).CollectAsync(Context(), Ct));
        Assert.True(empty.Monitored);
        Assert.Null(empty.LastBackupAt);
        Assert.Equal("unknown", empty.Severity);
    }
}
