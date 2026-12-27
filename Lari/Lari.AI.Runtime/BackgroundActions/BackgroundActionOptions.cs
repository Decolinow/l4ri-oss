using Lari.AI.Core.BackgroundActions.Domain;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.BackgroundActions;

/// <summary>
/// Settings of background (detached) tool actions, read from <c>Lari:Runtime:BackgroundActions</c>. A value outside its range is a
/// configuration error and stops the host at startup (<see cref="Validate"/>), so a typo never silently changes how long a
/// side-effecting action may wait or run.
/// </summary>
public sealed class BackgroundActionOptions
{
    /// <summary>Configuration section name.</summary>
    public const string ConfigurationSection = "Lari:Runtime:BackgroundActions";

    /// <summary>Starts the executor and the sweeps in this process. Turn it off on replicas that must only accept requests. Default <c>true</c>.</summary>
    public bool ExecutorEnabled { get; set; } = true;

    /// <summary>How long a pending action waits for a decision before it expires (1 minute to 365 days). Default 7 days.</summary>
    public TimeSpan PendingExpiry { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long a finished action (and its result) is kept before the cleanup sweep deletes it (1 hour to 3650 days). Default 30 days.</summary>
    public TimeSpan ResultRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How often the executor looks for approved actions (100 milliseconds to 5 minutes). Default 2 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How many actions this process runs at once (1 to 64). Default 4.</summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>How long a claim lasts before another executor may treat the action as interrupted (10 seconds to 1 hour). The running executor renews it. Default 1 minute.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The shortest time between two progress reports of one action that are stored and published; closer ones are dropped (0 to 1 hour). Default 1 second.</summary>
    public TimeSpan ProgressMinInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest one attempt may run when the tool declares no timeout of its own (1 second to 24 hours). Default 10 minutes.</summary>
    public TimeSpan ExecutionTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Attempts of an action whose tool is retry-safe (1 to 10). A tool that is not retry-safe is always tried once. Default 3.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>The wait before the first retry; it doubles each time, up to 10 minutes (1 second to 10 minutes). Default 10 seconds.</summary>
    public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the expiry, crash-recovery and retention sweeps run (1 second to 1 hour). Default 30 seconds.</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most characters of a result kept on the action (256 to 1,000,000). The rest is cut. Default 32000.</summary>
    public int MaxResultCharacters { get; set; } = 32_000;

    /// <summary>How many actions of one user may wait for approval at once (1 to 200). A request over it is refused and the model is told. Default 100.</summary>
    public int MaxPendingPerUser { get; set; } = 100;

    /// <summary>How many actions of one user may be queued (approved, not started) or running at once (1 to 200). A request over it is refused and the model is told. Default 50.</summary>
    public int MaxActivePerUser { get; set; } = 50;

    /// <summary>How many actions of one tenant may be queued or running at once (1 to 200). A request over it is refused and the model is told. Default 200.</summary>
    public int MaxActivePerTenant { get; set; } = 200;

    /// <summary>How many actions of one tenant this process runs at once (1 to 64; never more than <see cref="MaxConcurrency"/> in effect). The rest of that tenant's actions wait. The default equals the default of <see cref="MaxConcurrency"/>, so a stock install is not slowed; lower it to keep slots free for other tenants. Default 4.</summary>
    public int MaxConcurrencyPerTenant { get; set; } = 4;

    /// <summary>Longest wait, 10 minutes, between two attempts of one action.</summary>
    public TimeSpan MaxRetryBackoff { get; } = TimeSpan.FromMinutes(10);

    /// <summary>The wait before attempt number <paramref name="nextAttempt"/> (2 or more).</summary>
    public TimeSpan BackoffFor(int nextAttempt)
    {
        var exponent = Math.Clamp(nextAttempt - 2, 0, 20);
        var ticks = RetryBackoff.Ticks * Math.Pow(2, exponent);
        return ticks >= MaxRetryBackoff.Ticks ? MaxRetryBackoff : TimeSpan.FromTicks((long)ticks);
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the first setting that is out of range.</summary>
    public BackgroundActionOptions Validate()
    {
        Require(PendingExpiry, TimeSpan.FromMinutes(1), TimeSpan.FromDays(365), nameof(PendingExpiry));
        Require(ResultRetention, TimeSpan.FromHours(1), TimeSpan.FromDays(3650), nameof(ResultRetention));
        Require(PollInterval, TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(5), nameof(PollInterval));
        Require(LeaseDuration, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1), nameof(LeaseDuration));
        Require(ProgressMinInterval, TimeSpan.Zero, TimeSpan.FromHours(1), nameof(ProgressMinInterval));
        Require(ExecutionTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromHours(24), nameof(ExecutionTimeout));
        Require(RetryBackoff, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10), nameof(RetryBackoff));
        Require(SweepInterval, TimeSpan.FromSeconds(1), TimeSpan.FromHours(1), nameof(SweepInterval));
        Require(MaxConcurrency, 1, 64, nameof(MaxConcurrency));
        Require(MaxAttempts, 1, 10, nameof(MaxAttempts));
        Require(MaxResultCharacters, 256, 1_000_000, nameof(MaxResultCharacters));
        Require(MaxPendingPerUser, 1, BackgroundActionQuery.MaxLimit, nameof(MaxPendingPerUser));
        Require(MaxActivePerUser, 1, BackgroundActionQuery.MaxLimit, nameof(MaxActivePerUser));
        Require(MaxActivePerTenant, 1, BackgroundActionQuery.MaxLimit, nameof(MaxActivePerTenant));
        Require(MaxConcurrencyPerTenant, 1, 64, nameof(MaxConcurrencyPerTenant));
        return this;
    }

    private static void Require(TimeSpan value, TimeSpan min, TimeSpan max, string name)
    {
        if (value < min || value > max)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{name} must be between {min} and {max}, but is {value}.");
        }
    }

    private static void Require(int value, int min, int max, string name)
    {
        if (value < min || value > max)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{name} must be between {min} and {max}, but is {value}.");
        }
    }

    /// <summary>Reads and validates the options. An unparsable or out-of-range value throws.</summary>
    public static BackgroundActionOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new BackgroundActionOptions();
        if (configuration is null)
        {
            return options.Validate();
        }

        var section = configuration.GetSection(ConfigurationSection);
        options.ExecutorEnabled = ReadBool(section, nameof(ExecutorEnabled), options.ExecutorEnabled);
        options.PendingExpiry = ReadSpan(section, nameof(PendingExpiry), options.PendingExpiry);
        options.ResultRetention = ReadSpan(section, nameof(ResultRetention), options.ResultRetention);
        options.PollInterval = ReadSpan(section, nameof(PollInterval), options.PollInterval);
        options.LeaseDuration = ReadSpan(section, nameof(LeaseDuration), options.LeaseDuration);
        options.ProgressMinInterval = ReadSpan(section, nameof(ProgressMinInterval), options.ProgressMinInterval);
        options.ExecutionTimeout = ReadSpan(section, nameof(ExecutionTimeout), options.ExecutionTimeout);
        options.RetryBackoff = ReadSpan(section, nameof(RetryBackoff), options.RetryBackoff);
        options.SweepInterval = ReadSpan(section, nameof(SweepInterval), options.SweepInterval);
        options.MaxConcurrency = ReadInt(section, nameof(MaxConcurrency), options.MaxConcurrency);
        options.MaxAttempts = ReadInt(section, nameof(MaxAttempts), options.MaxAttempts);
        options.MaxResultCharacters = ReadInt(section, nameof(MaxResultCharacters), options.MaxResultCharacters);
        options.MaxPendingPerUser = ReadInt(section, nameof(MaxPendingPerUser), options.MaxPendingPerUser);
        options.MaxActivePerUser = ReadInt(section, nameof(MaxActivePerUser), options.MaxActivePerUser);
        options.MaxActivePerTenant = ReadInt(section, nameof(MaxActivePerTenant), options.MaxActivePerTenant);
        options.MaxConcurrencyPerTenant = ReadInt(section, nameof(MaxConcurrencyPerTenant), options.MaxConcurrencyPerTenant);
        return options.Validate();
    }

    private static bool ReadBool(IConfiguration section, string name, bool fallback)
    {
        var text = section[name];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        return bool.TryParse(text, out var value)
            ? value
            : throw new InvalidOperationException($"{ConfigurationSection}:{name} must be true or false, but is '{text}'.");
    }

    private static int ReadInt(IConfiguration section, string name, int fallback)
    {
        var text = section[name];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        return int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException($"{ConfigurationSection}:{name} must be a whole number, but is '{text}'.");
    }

    private static TimeSpan ReadSpan(IConfiguration section, string name, TimeSpan fallback)
    {
        var text = section[name];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        return TimeSpan.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException($"{ConfigurationSection}:{name} must be a time span such as 7.00:00:00 or 00:00:30, but is '{text}'.");
    }
}
