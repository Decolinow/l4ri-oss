using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Billing.Generation;

/// <summary>
/// How long the job ledger keeps the provider data of a pending job and how the opt-in sweep of pending jobs behaves, read from
/// <c>Lari:Billing:GenerationJobs</c>. The sweep is off unless <c>Enabled</c> is <c>true</c>.
/// </summary>
/// <param name="SweepEnabled"><c>Lari:Billing:GenerationJobs:Enabled</c>, default <c>false</c>: asks providers about the pending jobs that are overdue.</param>
/// <param name="PollInterval"><c>PollIntervalMinutes</c>, default 15: the time between two sweeps.</param>
/// <param name="MinAge"><c>MinAgeMinutes</c>, default 120: a pending job is overdue once it is this old.</param>
/// <param name="UnknownAfter"><c>UnknownAfterHours</c>, default 48: a job still unresolved at this age is closed as unknown.</param>
/// <param name="ProviderDataRetention"><c>ProviderDataRetentionHours</c>, default 72: how long the encrypted provider data of a pending job is kept.</param>
/// <param name="BatchSize"><c>BatchSize</c>, default 50: jobs handled per sweep.</param>
public sealed record GenerationJobOptions(
    bool SweepEnabled = false,
    TimeSpan? PollInterval = null,
    TimeSpan? MinAge = null,
    TimeSpan? UnknownAfter = null,
    TimeSpan? ProviderDataRetention = null,
    int BatchSize = 50)
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Lari:Billing:GenerationJobs";

    /// <summary>The time between two sweeps.</summary>
    public TimeSpan EffectivePollInterval => PollInterval is { } value && value > TimeSpan.Zero ? value : TimeSpan.FromMinutes(15);

    /// <summary>The age at which a pending job is overdue.</summary>
    public TimeSpan EffectiveMinAge => MinAge is { } value && value >= TimeSpan.Zero ? value : TimeSpan.FromHours(2);

    /// <summary>The age at which an unresolved job is closed as unknown.</summary>
    public TimeSpan EffectiveUnknownAfter => UnknownAfter is { } value && value > TimeSpan.Zero ? value : TimeSpan.FromHours(48);

    /// <summary>How long the provider data of a pending job is kept.</summary>
    public TimeSpan EffectiveProviderDataRetention => ProviderDataRetention is { } value && value > TimeSpan.Zero ? value : TimeSpan.FromHours(72);

    /// <summary>Jobs handled per sweep.</summary>
    public int EffectiveBatchSize => BatchSize > 0 ? BatchSize : 50;

    /// <summary>Binds the <c>Lari:Billing:GenerationJobs</c> section.</summary>
    public static GenerationJobOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        return new GenerationJobOptions(
            bool.TryParse(section["Enabled"], out var enabled) && enabled,
            Span(section["PollIntervalMinutes"], TimeSpan.FromMinutes),
            Span(section["MinAgeMinutes"], TimeSpan.FromMinutes),
            Span(section["UnknownAfterHours"], TimeSpan.FromHours),
            Span(section["ProviderDataRetentionHours"], TimeSpan.FromHours),
            int.TryParse(section["BatchSize"], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var batch) && batch > 0
                ? batch
                : 50);
    }

    private static TimeSpan? Span(string? text, Func<double, TimeSpan> unit)
        => double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0
            ? unit(value)
            : null;
}
