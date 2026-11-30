using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>The run limits and the rate limits in force, read from the registered <see cref="RuntimeLimits"/> and <see cref="LariRateLimitingOptions"/>.</summary>
public sealed class LimitsStatusContributor(RuntimeLimits? runtimeLimits = null, LariRateLimitingOptions? rateLimiting = null) : ISystemStatusContributor
{
    /// <summary>The key of this contributor's section (<c>limits</c>) in the status answer.</summary>
    public const string SectionKey = "limits";

    /// <inheritdoc/>
    public string Key => SectionKey;

    /// <inheritdoc/>
    /// <remarks>Host scope.</remarks>
    public StatusScope Scope => StatusScope.Host;

    /// <inheritdoc/>
    /// <remarks>Always <c>ok</c>; the data is a <see cref="SystemStatusLimits"/>. Durations are whole seconds (0 means no limit). Falls back to <see cref="RuntimeLimits.Default"/> and default rate limits when the host registered none.</remarks>
    public ValueTask<StatusSection> CollectAsync(StatusContext context, CancellationToken cancellationToken)
    {
        var rate = rateLimiting ?? new LariRateLimitingOptions();
        var limits = runtimeLimits ?? RuntimeLimits.Default;
        var data = new SystemStatusLimits(
            rate.Enabled,
            rate.RunsPermitPerMinute,
            rate.AuthPermitPerMinute,
            limits.MaxIterations,
            limits.MaxToolCalls,
            limits.MaxDelegationDepth,
            limits.MaxParallelToolCalls,
            (long)limits.MaxExecutionDuration.TotalSeconds,
            (long)limits.MaxIndividualToolDuration.TotalSeconds,
            (long)limits.ModelStreamIdleTimeout.TotalSeconds);
        return ValueTask.FromResult(new StatusSection(Key, StatusSeverity.Ok, null, data, []));
    }
}
