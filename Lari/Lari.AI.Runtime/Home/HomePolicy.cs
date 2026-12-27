using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Tools.Domain;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Home;

/// <summary>Why a home request was not allowed.</summary>
/// <param name="Code">A stable code.</param>
/// <param name="Message">What the agent may tell the user.</param>
public sealed record HomeRefusal(string Code, string Message);

/// <summary>The request after the checks.</summary>
/// <param name="Actor">Who asks.</param>
/// <param name="Entity">The entity.</param>
/// <param name="Risk">The class of the action.</param>
/// <param name="Limits">The limits of the tenant.</param>
public sealed record HomeAccess(HomeActor Actor, HomeEntity Entity, HomeRiskClass Risk, HomeLimits Limits);

/// <summary>The checks every home tool call goes through, and the audit of what happened.</summary>
public sealed class HomePolicy(
    IHomeAutomationClient client,
    IHomeEntityGrantStore grants,
    IHomeLimitsStore limits,
    IHomeAuditSink audit,
    IHomeActorResolver actors,
    HomeOptions options,
    TimeProvider? timeProvider = null,
    ILogger<HomePolicy>? logger = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>The installation settings.</summary>
    public HomeOptions Options => options;

    /// <summary>The actor of the call.</summary>
    public ValueTask<HomeActor> ActorAsync(ToolInvocationContext context, CancellationToken cancellationToken)
        => actors.ResolveAsync(context, cancellationToken);

    /// <summary>The limits of the tenant.</summary>
    public async ValueTask<HomeLimits> LimitsAsync(string tenantId, CancellationToken cancellationToken)
        => await limits.GetAsync(tenantId, cancellationToken).ConfigureAwait(false) ?? options.DefaultLimits;

    /// <summary>The entities the actor may use: the list of their profile and, except for guests, their own list.</summary>
    public async ValueTask<HashSet<string>> GrantedAsync(HomeActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var granted = new HashSet<string>(
            await grants.GetGrantsAsync(actor.TenantId, HomeGrantSubject.For(actor.Profile), cancellationToken).ConfigureAwait(false),
            StringComparer.Ordinal);
        if (actor.Profile != HomeProfile.Guest && actor.UserId is { } userId)
            granted.UnionWith(await grants.GetGrantsAsync(actor.TenantId, HomeGrantSubject.User(userId), cancellationToken).ConfigureAwait(false));
        return granted;
    }

    /// <summary>What administrators set per entity.</summary>
    public async ValueTask<Dictionary<string, HomeEntitySettings>> SettingsAsync(string tenantId, CancellationToken cancellationToken)
        => (await grants.ListSettingsAsync(tenantId, cancellationToken).ConfigureAwait(false))
            .ToDictionary(item => item.EntityId, StringComparer.Ordinal);

    /// <summary>A refusal when the home cannot be reached now. Nothing is kept for later.</summary>
    public async ValueTask<HomeRefusal?> CheckOnlineAsync(string tenantId, CancellationToken cancellationToken)
    {
        var health = await client.GetHealthAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return health.Status switch
        {
            HomeConnectionStatus.Connected => null,
            HomeConnectionStatus.NotConfigured => new("home_not_configured", "No home is connected."),
            HomeConnectionStatus.TokenRejected => new("home_token_rejected", "The home refused the token. An administrator has to save a new one."),
            _ => new("home_offline", health.LastSeenAt is { } seen
                ? $"I cannot reach the home since {seen.ToUniversalTime():HH:mm} UTC. Nothing was queued."
                : "I cannot reach the home. Nothing was queued.")
        };
    }

    /// <summary>Whether the actor may use the entity, and at which class the action is; a <c>null</c> action is a read.</summary>
    public async ValueTask<(HomeAccess? Access, HomeRefusal? Refusal, HomeActor Actor)> CheckAsync(
        ToolInvocationContext context, string entityId, string? action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var actor = await ActorAsync(context, cancellationToken).ConfigureAwait(false);
        // The grant comes first, so an entity that was not granted is not even looked up.
        if (!(await GrantedAsync(actor, cancellationToken).ConfigureAwait(false)).Contains(entityId))
            return (null, new("home_not_granted", "That entity is not available to this person."), actor);

        // A read of a home that is away gets the last known state, which the tool marks as stale. An action is refused.
        var offline = await CheckOnlineAsync(context.TenantId, cancellationToken).ConfigureAwait(false);
        if (offline is not null && (action is not null || offline.Code != "home_offline"))
            return (null, offline, actor);

        var entity = await client.GetEntityAsync(context.TenantId, entityId, cancellationToken).ConfigureAwait(false);
        if (entity is null) return (null, offline ?? new("home_not_found", "The home has no such entity."), actor);

        var risk = HomeRiskClass.Read;
        if (action is not null)
        {
            if (HomeRiskClassifier.IsReadOnlyByDefault(entity.Domain))
                return (null, new("home_read_only", "Lari only reads this kind of device. Nothing can be done with it."), actor);

            var settings = await SettingsAsync(context.TenantId, cancellationToken).ConfigureAwait(false);
            risk = HomeRiskRules.Apply(
                entity.Domain,
                HomeRiskClassifier.Classify(entity.Domain, entity.DeviceClass, action),
                settings.GetValueOrDefault(entityId)?.RaisedRisk);
            risk = await RaiseForSceneAsync(context.TenantId, entity, risk, settings, cancellationToken).ConfigureAwait(false);
            if (risk > actor.MaxRisk)
                return (null, new("home_profile", "This person may not do that in the home."), actor);
        }

        return (new HomeAccess(actor, entity, risk, await LimitsAsync(context.TenantId, cancellationToken).ConfigureAwait(false)), null, actor);
    }

    // A scene sets the state of other entities, so it is as dangerous as the worst of them: turning one on may unlock a door.
    private async ValueTask<HomeRiskClass> RaiseForSceneAsync(
        string tenantId, HomeEntity scene, HomeRiskClass risk, Dictionary<string, HomeEntitySettings> settings, CancellationToken cancellationToken)
    {
        if (scene.Domain != "scene"
            || !scene.Attributes.TryGetValue("entity_id", out var value) || value is not IEnumerable<object?> members)
            return risk;

        foreach (var id in members.OfType<string>())
        {
            var member = await client.GetEntityAsync(tenantId, id, cancellationToken).ConfigureAwait(false);
            // A member the home does not report cannot be judged.
            var reached = member is null ? HomeRiskClass.High : HomeRiskClassifier.ClassifyEntity(member.Domain, member.DeviceClass);
            if (member is not null) reached = HomeRiskRules.Apply(member.Domain, reached, settings.GetValueOrDefault(id)?.RaisedRisk);
            risk = HomeRiskRules.Raise(risk, reached);
        }

        return risk;
    }

    /// <summary>Writes an audit record. A failed audit is logged and does not undo what already happened.</summary>
    public async ValueTask AuditAsync(
        HomeActor actor, string entityId, string action, HomeRiskClass risk, HomeAuditResult result,
        Func<HomeAuditEntry, HomeAuditEntry>? complete = null)
    {
        var entry = new HomeAuditEntry(Guid.NewGuid(), _time.GetUtcNow(), actor, entityId, action, risk, result);
        try
        {
            // Not the caller's token: a caller that goes away must not lose the record.
            await audit.WriteAsync(complete?.Invoke(entry) ?? entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "The home audit of {Action} on {EntityId} could not be written.", action, entityId);
        }
    }
}
