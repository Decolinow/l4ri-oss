using Lari.AI.Core.Memory.Vector;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>The settings of the vector job worker (<c>Memory:VectorJobs:*</c>).</summary>
public sealed class MemoryVectorJobOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Memory:VectorJobs";

    /// <summary>When false no worker runs: queued vector writes wait (a save still succeeds and queues its write).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long the worker sleeps when no job is due.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The most jobs one pass claims.</summary>
    public int BatchSize { get; set; } = 16;

    /// <summary>The most jobs of a pass that embed at the same time (a rate bound for the provider).</summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>How long a claimed job is owned; an expired lease is claimed again.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Attempts before a job whose provider or store keeps failing is dead.</summary>
    public int MaxAttempts { get; set; } = 8;

    /// <summary>Attempts before a job that keeps meeting a used-up budget is dead (a budget block is not a fault, so the cap is generous).</summary>
    public int BudgetMaxAttempts { get; set; } = 100;

    /// <summary>The first retry delay; every further attempt doubles it.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest retry delay.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long dead jobs are kept.</summary>
    public TimeSpan DeadRetention { get; set; } = MemoryVectorJobRetention.Dead;

    /// <summary>How long done jobs are kept.</summary>
    public TimeSpan DoneRetention { get; set; } = MemoryVectorJobRetention.Done;

    /// <summary>How often the worker purges the dead and done jobs that are past their retention.</summary>
    public TimeSpan PurgeInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Binds the <c>Memory:VectorJobs</c> section.</summary>
    public static MemoryVectorJobOptions FromConfiguration(IConfiguration configuration)
    {
        var options = new MemoryVectorJobOptions();
        configuration.GetSection(SectionName).Bind(options);
        return options;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the key when a value is outside its range, so a bad setting stops the host at start.</summary>
    public void Validate()
    {
        if (PollInterval <= TimeSpan.Zero || LeaseDuration <= TimeSpan.Zero || RetryBaseDelay <= TimeSpan.Zero
            || RetryMaxDelay < RetryBaseDelay || PurgeInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                "Memory:VectorJobs: PollInterval, LeaseDuration, RetryBaseDelay and PurgeInterval must be positive and RetryMaxDelay at least RetryBaseDelay.");
        }

        if (BatchSize is < 1 or > 500 || MaxConcurrency is < 1 or > 64 || MaxAttempts is < 1 or > 50 || BudgetMaxAttempts is < 1 or > 1000)
        {
            throw new InvalidOperationException(
                "Memory:VectorJobs: BatchSize must be 1..500, MaxConcurrency 1..64, MaxAttempts 1..50 and BudgetMaxAttempts 1..1000.");
        }

        if (DeadRetention < TimeSpan.FromHours(1) || DoneRetention < TimeSpan.FromMinutes(1))
        {
            throw new InvalidOperationException("Memory:VectorJobs: DeadRetention must be at least 1 hour and DoneRetention at least 1 minute.");
        }
    }
}
