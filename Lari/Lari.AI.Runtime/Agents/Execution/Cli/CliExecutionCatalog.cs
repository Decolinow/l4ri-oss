using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>A host-provisioned profile and its authorized provider connections.</summary>
public sealed record CliExecutionProfile(
    string Id,
    string TenantId,
    string ExecutionKind,
    string Revision,
    bool IsEnabled,
    IReadOnlyList<CliProviderConnection> Connections)
{
    /// <summary>Operator attestation that spend on this profile is capped outside Lari.</summary>
    public bool BudgetContained { get; init; }

    /// <summary>The attempt's model traffic goes through the metering gateway (<c>BudgetContainment: Gateway</c>); it implies <see cref="BudgetContained"/>.</summary>
    public bool GatewayMetered { get; init; }

    /// <summary>Stops an attempt once the usage its CLI reports passes this many tokens (0 = no cap).</summary>
    public int MaxTokensPerAttempt { get; init; }

    /// <summary>Lowers the attempt's cap to the remaining budget headroom (and the Claude Code dollar cap to the remaining USD budget).</summary>
    public bool CapFromBudget { get; init; }

    /// <summary>Delegations one attempt may start through the bridge; 0 means the profile does not allow delegation.</summary>
    public int MaxDelegationsPerAttempt { get; init; }
}

/// <summary>Provider configuration metadata; credentials stay in the host secret store.</summary>
public sealed record CliProviderConnection(
    string Id,
    string Provider,
    string Revision,
    bool IsEnabled,
    IReadOnlyList<string> Models);

/// <summary>
/// The profile, connection and model chosen for an attempt.
/// </summary>
/// <param name="Profile">The execution profile.</param>
/// <param name="Connection">The provider connection of the profile.</param>
/// <param name="Model">The model id.</param>
public sealed record CliExecutionSelection(CliExecutionProfile Profile, CliProviderConnection Connection, string Model);

/// <summary>Creates the process plan after tenant-scoped selection has been validated.</summary>
public interface ICliExecutionPlanFactory
{
    /// <summary>Creates the plan of the attempt for the selection.</summary>
    ValueTask<CliExecutionPlan> CreateAsync(
        AgentExecutionContext context,
        CliExecutionSelection selection,
        CancellationToken cancellationToken);
}

/// <summary>Resolves the selection from the catalog and has the factory create the plan.</summary>
public sealed class CatalogCliExecutionPlanResolver(
    CliExecutionCatalog catalog,
    ICliExecutionPlanFactory planFactory,
    CliAgentOptions? options = null) : ICliExecutionPlanResolver, IBudgetContainmentProbe
{
    /// <inheritdoc />
    public BudgetContainment Assess(AgentExecutionContext context)
    {
        var required = options?.BudgetPolicy == CliBudgetPolicy.RequireContainment;
        try
        {
            var profile = catalog.Resolve(context.Request.TenantId, context.Agent).Profile;
            return new BudgetContainment(required, required && profile.BudgetContained, profile.CapFromBudget);
        }
        catch (LariException)
        {
            // An unresolvable route fails with its own error when the attempt starts; it is not a budget matter.
            return new BudgetContainment(false, false);
        }
    }

    /// <inheritdoc />
    public AttemptAllowanceLimits AllowanceLimits(AgentExecutionContext context)
    {
        try
        {
            var profile = catalog.Resolve(context.Request.TenantId, context.Agent).Profile;
            return new AttemptAllowanceLimits(
                profile.MaxTokensPerAttempt,
                options?.Profiles.FirstOrDefault(item => item.Id == profile.Id && item.TenantId == profile.TenantId)?.MaxBudgetUsd ?? 0m,
                TimeSpan.FromSeconds(options?.TimeoutSeconds ?? 600));
        }
        catch (LariException)
        {
            return default;
        }
    }

    /// <summary>The attempt's token cap: the profile's static cap, lowered to the budget headroom when the profile opts in and the runtime found one.</summary>
    internal static int EffectiveCap(CliExecutionProfile profile, AgentExecutionUsage? usage)
    {
        var cap = (long)profile.MaxTokensPerAttempt;
        if (profile.CapFromBudget && usage?.HeadroomTokens is { } headroom && headroom > 0)
            cap = cap > 0 ? Math.Min(cap, headroom) : headroom;
        return (int)Math.Min(int.MaxValue, cap);
    }

    /// <inheritdoc />
    public ValueTask<CliExecutionPlan> ResolveAsync(AgentExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var selection = catalog.Resolve(context.Request.TenantId, context.Agent);
        context.Usage?.SetRoute(selection.Connection.Provider, selection.Model);
        context.Usage?.SetLimit(EffectiveCap(selection.Profile, context.Usage));
        context.Usage?.SetDelegationLimit(selection.Profile.MaxDelegationsPerAttempt);
        return planFactory.CreateAsync(context, selection, cancellationToken);
    }
}

/// <summary>
/// Resolves an exact profile, connection and model from a host-supplied tenant catalog.
/// The host must refresh this catalog when its configuration changes.
/// </summary>
public sealed class CliExecutionCatalog
{
    private readonly IReadOnlyList<CliExecutionProfile> _profiles;

    /// <summary>Creates a catalog from the profiles.</summary>
    public CliExecutionCatalog(IEnumerable<CliExecutionProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        _profiles = profiles.Select(profile => profile with
        {
            Connections = profile.Connections.Select(connection => connection with
            {
                Models = connection.Models.ToArray()
            }).ToArray()
        }).ToArray();
        if (_profiles.GroupBy(profile => (profile.TenantId, profile.Id)).Any(group => group.Count() > 1))
            throw new ArgumentException("Duplicate tenant profile ID.", nameof(profiles));
    }

    /// <summary>Enabled profiles visible to one tenant, for the administration catalog.</summary>
    public IReadOnlyList<CliExecutionProfile> ListForTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return _profiles.Where(profile => profile.IsEnabled
            && string.Equals(profile.TenantId, tenantId, StringComparison.Ordinal)).ToArray();
    }

    /// <summary>
    /// Selects the profile, connection and model the agent names, among the enabled ones of the tenant. Throws a <see cref="Lari.AI.Core.Shared.Errors.LariException"/> (invalid request) when the profile, the connection or the model is unavailable.
    /// </summary>
    public CliExecutionSelection Resolve(string tenantId, AgentDefinition agent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(agent);
        var profile = _profiles.SingleOrDefault(item =>
            string.Equals(item.TenantId, tenantId, StringComparison.Ordinal)
            && string.Equals(item.Id, agent.ExecutionProfileId, StringComparison.Ordinal));
        if (profile is null || !profile.IsEnabled
            || !string.Equals(profile.ExecutionKind, agent.ExecutionKind, StringComparison.Ordinal))
            throw new LariException(LariErrorCategory.InvalidRequest, "The execution profile is unavailable.");

        var matchingConnections = profile.Connections.Where(item =>
            string.Equals(item.Id, agent.ProviderConnectionId, StringComparison.Ordinal)).ToArray();
        if (matchingConnections.Length != 1 || !matchingConnections[0].IsEnabled)
            throw new LariException(LariErrorCategory.InvalidRequest, "The provider connection is unavailable.");
        var connection = matchingConnections[0];
        if (string.IsNullOrWhiteSpace(agent.ModelId) || !connection.Models.Contains(agent.ModelId, StringComparer.Ordinal))
            throw new LariException(LariErrorCategory.InvalidRequest, "The model is unavailable for this connection.");
        return new CliExecutionSelection(profile, connection, agent.ModelId);
    }
}
