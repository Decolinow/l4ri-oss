using System.ComponentModel;
using System.Text.Json;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Runtime.Home;

/// <summary>
/// The <c>home.*</c> tools. Each action tool runs only actions of its class. Medium actions need the user's own yes in a later
/// message; high ones wait for a console approval, which a spoken answer never gives.
/// </summary>
public sealed class HomeTools(
    HomePolicy policy,
    HomeActionGuard guard,
    IHomeAutomationClient client,
    IRunStore runs,
    TimeProvider? timeProvider = null)
{
    private const string EntityHelp = "The entity id, as home.list_entities returns it.";
    private const string ActionHelp = "The action without the domain, for example turn_on.";
    private const string StaleNotice =
        "The home cannot be reached. These are the last known states and may be out of date: say that to the user.";
    private const string DataHelp = "Values of the action as an object, for example {\"temperature\": 21}. It cannot name targets.";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>The <c>home.list_entities</c> tool.</summary>
    [LariTool(HomeToolNames.ListEntities, Annotation = "Looking at the home", Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Lists the entities of the home this person may use, with their state and risk class.")]
    public async Task<string> ListEntities(
        ToolInvocationContext context,
        [Description("Only this domain, for example light.")] string? domain = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var actor = await policy.ActorAsync(context, cancellationToken).ConfigureAwait(false);
        var offline = await policy.CheckOnlineAsync(context.TenantId, cancellationToken).ConfigureAwait(false);
        if (offline is not null && offline.Code != "home_offline")
            return HomeText.Error(offline.Code, offline.Message);

        var granted = await policy.GrantedAsync(actor, cancellationToken).ConfigureAwait(false);
        var settings = await policy.SettingsAsync(context.TenantId, cancellationToken).ConfigureAwait(false);
        var limits = await policy.LimitsAsync(context.TenantId, cancellationToken).ConfigureAwait(false);
        var matches = (await client.ListEntitiesAsync(context.TenantId, cancellationToken).ConfigureAwait(false))
            .Where(entity => granted.Contains(entity.EntityId)
                && (string.IsNullOrWhiteSpace(domain) || string.Equals(entity.Domain, domain.Trim(), StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (offline is not null && matches.Count == 0)
            return HomeText.Error(offline.Code, offline.Message);
        var length = NameLength(limits);
        return HomeText.Json(new
        {
            untrustedData = HomeText.UntrustedNotice,
            stale = offline is not null,
            staleNotice = offline is null ? null : StaleNotice,
            total = matches.Count,
            entities = matches.Take(limits.MaxListedEntities).Select(entity => new
            {
                entityId = entity.EntityId,
                name = HomeText.Name(entity, length),
                area = entity.Area is null ? null : HomeText.Clip(entity.Area, length),
                state = HomeText.Clip(entity.State, length),
                risk = (HomeRiskClassifier.IsReadOnlyByDefault(entity.Domain)
                    ? HomeRiskClass.Read
                    : HomeRiskRules.Apply(
                        entity.Domain,
                        HomeRiskClassifier.ClassifyEntity(entity.Domain, entity.DeviceClass),
                        settings.GetValueOrDefault(entity.EntityId)?.RaisedRisk)).ToString()
            })
        });
    }

    private int NameLength(HomeLimits limits) => limits.NameMaxLength ?? policy.Options.NameMaxLength;

    /// <summary>The <c>home.get_state</c> tool.</summary>
    [LariTool(HomeToolNames.GetState, Annotation = "Looking at the home", Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Reads the state of one entity of the home.")]
    public async Task<string> GetState(
        ToolInvocationContext context,
        [Description(EntityHelp)] string entityId,
        CancellationToken cancellationToken = default)
    {
        var (access, refusal, actor) = await policy.CheckAsync(context, entityId, null, cancellationToken).ConfigureAwait(false);
        if (access is null)
        {
            await policy.AuditAsync(actor, entityId, HomeAuditEntry.ReadAction, HomeRiskClass.Read, HomeAuditResult.Refused,
                entry => entry with { Detail = refusal!.Code }).ConfigureAwait(false);
            return HomeText.Error(refusal!.Code, refusal.Message);
        }

        var entity = access.Entity;
        if (HomeRiskClassifier.IsPresence(entity.Domain)
            || HomeRiskClassifier.ClassifyEntity(entity.Domain, entity.DeviceClass) == HomeRiskClass.High)
            await policy.AuditAsync(actor, entityId, HomeAuditEntry.ReadAction, HomeRiskClass.Read, HomeAuditResult.Succeeded).ConfigureAwait(false);

        var stale = await policy.CheckOnlineAsync(context.TenantId, cancellationToken).ConfigureAwait(false) is not null;
        return HomeText.Json(new
        {
            untrustedData = HomeText.UntrustedNotice,
            stale,
            staleNotice = stale ? StaleNotice : null,
            entityId = entity.EntityId,
            name = HomeText.Name(entity, NameLength(access.Limits)),
            state = HomeText.Clip(entity.State),
            changedAt = entity.ChangedAt,
            attributes = HomeText.Attributes(entity)
        });
    }

    /// <summary>The <c>home.act_low</c> tool.</summary>
    [LariTool(HomeToolNames.ActLow, Annotation = "Acting on ${entityId}", Risk = ToolRisk.Write,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Runs a low risk action at once (lights, fans, media players, scenes, switches marked low). Say what was done.")]
    public Task<string> ActLow(
        ToolInvocationContext context,
        [Description(EntityHelp)] string entityId,
        [Description(ActionHelp)] string action,
        [Description(DataHelp)] JsonElement? data = null,
        CancellationToken cancellationToken = default)
        => ActAsync(HomeRiskClass.Low, context, entityId, action, data, cancellationToken);

    /// <summary>The <c>home.act_medium</c> tool.</summary>
    [LariTool(HomeToolNames.ActMedium, Annotation = "Acting on ${entityId}", Risk = ToolRisk.Write,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Runs a medium risk action (climate, blinds, vacuum, locking a door). The first call only asks: repeat the action and its "
        + "values to the user and ask them to confirm. After they answer yes, make the same call again.")]
    public Task<string> ActMedium(
        ToolInvocationContext context,
        [Description(EntityHelp)] string entityId,
        [Description(ActionHelp)] string action,
        [Description(DataHelp)] JsonElement? data = null,
        CancellationToken cancellationToken = default)
        => ActAsync(HomeRiskClass.Medium, context, entityId, action, data, cancellationToken);

    /// <summary>The <c>home.act_high</c> tool.</summary>
    [LariTool(HomeToolNames.ActHigh, Annotation = "Acting on ${entityId}", Risk = ToolRisk.Privileged,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Runs a high risk action (unlocking, garage, gate, alarm, siren, valve, scripts). It waits for an approval in the console; "
        + "a spoken answer never approves it.")]
    public Task<string> ActHigh(
        ToolInvocationContext context,
        [Description(EntityHelp)] string entityId,
        [Description(ActionHelp)] string action,
        [Description(DataHelp)] JsonElement? data = null,
        CancellationToken cancellationToken = default)
        => ActAsync(HomeRiskClass.High, context, entityId, action, data, cancellationToken);

    private async Task<string> ActAsync(
        HomeRiskClass toolClass, ToolInvocationContext context, string entityId, string action, JsonElement? data,
        CancellationToken cancellationToken)
    {
        if (!HomeText.TryReadData(data, out var values))
            return HomeText.Error("invalid_input", "data has to be an object of simple values.");
        HomeServiceCall call;
        try
        {
            call = new HomeServiceCall(entityId, action, values);
        }
        catch (ArgumentException exception)
        {
            return HomeText.Error("invalid_input", exception.Message);
        }

        var (access, refusal, actor) = await policy.CheckAsync(context, entityId, action, cancellationToken).ConfigureAwait(false);
        if (access is null)
            return await RefuseAsync(actor, call, toolClass, refusal!).ConfigureAwait(false);
        if (access.Risk != toolClass)
        {
            return await RefuseAsync(actor, call, access.Risk, new("home_wrong_tool",
                $"This action is {access.Risk} risk. Use {HomeRiskRules.ToolFor(access.Risk)}.")).ConfigureAwait(false);
        }

        if (toolClass == HomeRiskClass.High && !context.ApprovalGranted)
            return await RefuseAsync(actor, call, toolClass, new("home_approval_required", "This needs an approval in the console.")).ConfigureAwait(false);

        // A thermostat holding a range refuses a single target: say which values it takes before anyone is asked to confirm.
        if (NeedsRange(access.Entity, action, call.Data))
        {
            return await RefuseAsync(actor, call, toolClass, new("home_needs_range",
                "This thermostat keeps a temperature range now: send target_temp_low and target_temp_high instead of temperature.")).ConfigureAwait(false);
        }

        var userKey = actor.UserId ?? string.Empty;
        var rootRunId = (context.RootRunId ?? context.RunId).Value.ToString("N");
        var signature = HomeText.Signature(entityId, action, call.Data);
        var approvalId = toolClass == HomeRiskClass.High ? context.ToolUseId : null;
        if (toolClass == HomeRiskClass.Medium)
        {
            if (!await ConfirmedAsync(context, userKey, signature, rootRunId, cancellationToken).ConfigureAwait(false))
            {
                if (string.IsNullOrEmpty(context.SessionId) || context.FromDeterministicPlan)
                    return await RefuseAsync(actor, call, toolClass, new("home_cannot_confirm", "Nobody can confirm this here.")).ConfigureAwait(false);
                var question = HomeText.Question(
                    HomeText.Name(access.Entity, NameLength(access.Limits)), action, call.Data);
                // By voice the person only knows what this sentence says, so values it cannot say are not asked about.
                if (question is null && context.InputOrigin == InputOrigin.AlexaVoice)
                    return await RefuseAsync(actor, call, toolClass, new("home_cannot_confirm", "These values cannot be said aloud.")).ConfigureAwait(false);
                if (!guard.AskConfirmation(context.TenantId, userKey, context.SessionId, signature, rootRunId, policy.Options.ConfirmationLifetime, question))
                    return await RefuseAsync(actor, call, toolClass, new("home_one_question", "Ask about one action at a time.")).ConfigureAwait(false);
                await AuditAsync(actor, call, toolClass, HomeAuditResult.Pending, entry => entry with { Detail = "confirmation" }).ConfigureAwait(false);
                return HomeText.Json(new
                {
                    status = "confirmation_required",
                    message = "Nothing was done. Repeat the action with its values and ask the user to type a yes, saying how long the yes is valid "
                        + "(expiresInSeconds). After a yes, make the same call again. If the yes came too late, the same call asks again: "
                        + "ask the user once more, never refuse to retry.",
                    expiresInSeconds = (int)policy.Options.ConfirmationLifetime.TotalSeconds
                });
            }

            approvalId = $"confirmation:{rootRunId}";
        }

        if (guard.TryStartAction(context.TenantId, userKey, rootRunId, entityId, signature, access.Limits) is { } limited)
            return await RefuseAsync(actor, call, toolClass, new("home_limit", limited)).ConfigureAwait(false);

        var started = _time.GetTimestamp();
        var result = await CallAsync(context.TenantId, call, cancellationToken).ConfigureAwait(false);
        // A high action is sent once; so is anything that would undo itself the second time, such as a toggle.
        if (result.Outcome == HomeCallOutcome.Unreachable && toolClass != HomeRiskClass.High && call.IsRepeatable
            && _time.GetElapsedTime(started) < policy.Options.RetryWindow)
            result = await CallAsync(context.TenantId, call, cancellationToken).ConfigureAwait(false);

        var succeeded = result.Outcome == HomeCallOutcome.Succeeded;
        await AuditAsync(actor, call, toolClass, succeeded ? HomeAuditResult.Succeeded : HomeAuditResult.Failed, entry => entry with
        {
            StateBefore = access.Entity.State,
            StateAfter = result.StateAfter,
            Detail = result.Detail,
            Duration = _time.GetElapsedTime(started),
            ApprovalId = approvalId
        }).ConfigureAwait(false);

        return result.Outcome switch
        {
            HomeCallOutcome.Succeeded => HomeText.Json(new
            {
                status = "done",
                entityId,
                action,
                state = result.StateAfter is null ? null : HomeText.Clip(result.StateAfter)
            }),
            HomeCallOutcome.Unreachable => HomeText.Error("home_offline", "The home did not answer. Nothing was queued."),
            HomeCallOutcome.TokenRejected => HomeText.Error("home_token_rejected", "The home refused the token."),
            _ => HomeText.Error("home_failed", "The home reported an error.")
        };
    }

    private static bool NeedsRange(HomeEntity entity, string action, IReadOnlyDictionary<string, object?> data)
        => entity.Domain == "climate" && action == "set_temperature" && data.ContainsKey("temperature")
            && entity.Attributes.GetValueOrDefault("temperature") is null
            && (entity.Attributes.GetValueOrDefault("target_temp_low") is not null
                || entity.Attributes.GetValueOrDefault("target_temp_high") is not null);

    // Only the person's own message counts: the run of this very call, with no parent or root above it (the input of any other run may
    // have been written by a model), of the same person and session.
    private async ValueTask<bool> ConfirmedAsync(
        ToolInvocationContext context, string userKey, string signature, string rootRunId, CancellationToken cancellationToken)
    {
        // Audio never confirms: a voice note may be anybody's, forwarded or replayed.
        if (string.IsNullOrEmpty(context.SessionId) || context.FromDeterministicPlan
            || context.InputOrigin == InputOrigin.ChannelVoiceNote
            || (context.RootRunId is { } root && root != context.RunId))
            return false;
        var run = await runs.GetAsync(context.RunId, context.TenantId, cancellationToken).ConfigureAwait(false);
        return run is { ParentRunId: null, ExecutionMode: not AgentRunExecutionMode.Deterministic }
            && (run.RootRunId is null || run.RootRunId == run.Id)
            && run.SessionId == context.SessionId && run.UserId == context.UserId
            && HomeText.IsAffirmation(run.InputPreview)
            && guard.TryConfirm(context.TenantId, userKey, context.SessionId, signature, rootRunId, run.CreatedAt);
    }

    private async ValueTask<HomeCallResult> CallAsync(string tenantId, HomeServiceCall call, CancellationToken cancellationToken)
    {
        try
        {
            return await client.CallAsync(tenantId, call, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new HomeCallResult(HomeCallOutcome.Failed) { Detail = exception.GetType().Name };
        }
    }

    private async ValueTask<string> RefuseAsync(HomeActor actor, HomeServiceCall call, HomeRiskClass risk, HomeRefusal refusal)
    {
        var result = refusal.Code is "home_offline" or "home_token_rejected" ? HomeAuditResult.Failed : HomeAuditResult.Refused;
        await AuditAsync(actor, call, risk, result, entry => entry with { Detail = refusal.Code }).ConfigureAwait(false);
        return HomeText.Error(refusal.Code, refusal.Message);
    }

    private ValueTask AuditAsync(
        HomeActor actor, HomeServiceCall call, HomeRiskClass risk, HomeAuditResult result, Func<HomeAuditEntry, HomeAuditEntry> complete)
        => policy.AuditAsync(actor, call.EntityId, call.Action, risk, result, entry => complete(entry with { Data = call.Data }));
}
