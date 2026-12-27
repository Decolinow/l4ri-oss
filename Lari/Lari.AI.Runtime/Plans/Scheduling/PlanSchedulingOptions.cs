namespace Lari.AI.Runtime.Plans.Scheduling;

/// <summary>How the plan scheduler works. The limits of each plan are in <c>PlanLimits</c>.</summary>
public sealed class PlanSchedulingOptions
{
    /// <summary>The language of the final report: <c>pt-BR</c> or English.</summary>
    public string ReportLanguage { get; set; } = "en";
    /// <summary>Time between two sweeps.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>Lease of a plan; it is renewed while the plan is being advanced.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);
    /// <summary>Most plans taken in one sweep.</summary>
    public int MaxPlansPerSweep { get; set; } = 50;
    /// <summary>Wait before the first retry after a provider error or a lost worker; it doubles each time. A longer <c>retry-after</c> of the provider is waited instead.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>The longest retry wait, also when the provider asks for more.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>A run that no process here executes and that showed no sign of life for this long is lost.</summary>
    public TimeSpan LostRunAfter { get; set; } = TimeSpan.FromMinutes(2);
    /// <summary>Time between two heartbeats of a run the scheduler executes.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>The context window assumed for the assignee, in tokens.</summary>
    public int ContextWindowTokens { get; set; } = 200_000;
    /// <summary>Above this share of the window a revision starts a fresh run instead of continuing.</summary>
    public double MaxContinuedContextRatio { get; set; } = 0.7;
}
