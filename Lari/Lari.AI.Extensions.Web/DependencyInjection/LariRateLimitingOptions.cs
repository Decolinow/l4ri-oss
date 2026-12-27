using Microsoft.Extensions.Configuration;

namespace Lari.AI.Extensions.Web;

/// <summary>
/// Rate limits of the generic HTTP endpoints (<c>Lari:RateLimiting:*</c>). The defaults are the limits the host always had:
/// 30 run starts per user per minute and 10 authentication requests per client address per minute. A load test from few users
/// raises <see cref="RunsPermitPerMinute"/>; <see cref="Enabled"/> = false turns every limit off (tests, a trusted gateway that
/// limits in front of the API). The partition keys (tenant and user for runs, client address for authentication, and the typed identifier for sign-ins) are fixed.
/// </summary>
public sealed class LariRateLimitingOptions
{
    /// <summary>Default of <see cref="RunsPermitPerMinute"/>: 30 run starts per tenant and user per minute.</summary>
    public const int DefaultRunsPermitPerMinute = 30;
    /// <summary>Default of <see cref="AuthPermitPerMinute"/>: 10 authentication requests per client address per minute.</summary>
    public const int DefaultAuthPermitPerMinute = 10;
    /// <summary>Default of <see cref="AuthPermitPerIdentifier"/>: 10 sign-ins per identifier every 15 minutes.</summary>
    public const int DefaultAuthPermitPerIdentifier = 10;
    /// <summary>Default of <see cref="MemoryGraphPermitPerMinute"/>: 120 memory-graph reads per tenant and user per minute.</summary>
    public const int DefaultMemoryGraphPermitPerMinute = 120;
    /// <summary>Default of <see cref="MemoryGraphWritePermitPerMinute"/>: 6 memory-graph retries and extraction previews per tenant and user per minute.</summary>
    public const int DefaultMemoryGraphWritePermitPerMinute = 6;
    /// <summary>Largest accepted value (1,000,000) of any <c>PermitPerMinute</c> setting; the smallest is 1. A value outside the range makes <see cref="FromConfiguration"/> throw.</summary>
    public const int MaxPermitPerMinute = 1_000_000;

    /// <summary>The windows live in each process (the default): with several replicas every replica admits the full limit.</summary>
    public const string ProcessStore = "process";

    /// <summary>The windows live in Redis, so a limit holds across replicas (needs a host that registers an <c>ILariRateLimiterFactory</c> for it).</summary>
    public const string RedisStore = "redis";

    /// <summary><c>Lari:RateLimiting:Enabled</c>, default true.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// <c>Lari:RateLimiting:Store</c>: <c>process</c> (default) keeps the windows in each process, <c>redis</c> keeps them in Redis so a limit
    /// holds across replicas. The library only validates the value; the host that offers <c>redis</c> registers the matching
    /// <c>ILariRateLimiterFactory</c>.
    /// </summary>
    public string Store { get; init; } = ProcessStore;

    /// <summary><c>Lari:RateLimiting:Runs:PermitPerMinute</c>: run starts per tenant and user per minute (sliding window), default 30.</summary>
    public int RunsPermitPerMinute { get; init; } = DefaultRunsPermitPerMinute;

    /// <summary><c>Lari:RateLimiting:Auth:PermitPerMinute</c>: authentication requests per client address per minute (fixed window), default 10.</summary>
    public int AuthPermitPerMinute { get; init; } = DefaultAuthPermitPerMinute;

    /// <summary>
    /// <c>Lari:RateLimiting:Auth:PermitPerIdentifier</c>: password sign-ins per tenant and identifier every 15 minutes (fixed window),
    /// from any address, default 10. It applies besides <see cref="AuthPermitPerMinute"/>.
    /// </summary>
    public int AuthPermitPerIdentifier { get; init; } = DefaultAuthPermitPerIdentifier;

    /// <summary><c>Lari:RateLimiting:MemoryGraph:PermitPerMinute</c>: reads of the memory graph per tenant and user per minute (sliding window), default 120.</summary>
    public int MemoryGraphPermitPerMinute { get; init; } = DefaultMemoryGraphPermitPerMinute;

    /// <summary><c>Lari:RateLimiting:MemoryGraphWrite:PermitPerMinute</c>: retries and extraction previews of the memory graph per tenant and user per minute, default 6.</summary>
    public int MemoryGraphWritePermitPerMinute { get; init; } = DefaultMemoryGraphWritePermitPerMinute;

    /// <exception cref="InvalidOperationException">A value is not a number from 1 to 1000000: the host does not start.</exception>
    public static LariRateLimitingOptions FromConfiguration(IConfiguration? configuration)
    {
        if (configuration is null)
        {
            return new LariRateLimitingOptions();
        }

        var section = configuration.GetSection("Lari:RateLimiting");
        var options = new LariRateLimitingOptions
        {
            Enabled = ReadBool(section, "Enabled", true),
            RunsPermitPerMinute = ReadPermit(section, "Runs:PermitPerMinute", DefaultRunsPermitPerMinute),
            AuthPermitPerMinute = ReadPermit(section, "Auth:PermitPerMinute", DefaultAuthPermitPerMinute),
            AuthPermitPerIdentifier = ReadPermit(section, "Auth:PermitPerIdentifier", DefaultAuthPermitPerIdentifier),
            MemoryGraphPermitPerMinute = ReadPermit(section, "MemoryGraph:PermitPerMinute", DefaultMemoryGraphPermitPerMinute),
            MemoryGraphWritePermitPerMinute = ReadPermit(section, "MemoryGraphWrite:PermitPerMinute", DefaultMemoryGraphWritePermitPerMinute),
            Store = ReadStore(section),
        };
        return options;
    }

    private static string ReadStore(IConfigurationSection section)
    {
        var raw = section["Store"]?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return ProcessStore;
        }

        var value = raw.ToLowerInvariant();
        return value is ProcessStore or RedisStore
            ? value
            : throw new InvalidOperationException($"Lari:RateLimiting:Store '{raw}' is not supported. Allowed values: {ProcessStore}, {RedisStore}.");
    }

    private static bool ReadBool(IConfigurationSection section, string key, bool fallback)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return bool.TryParse(raw.Trim(), out var value)
            ? value
            : throw new InvalidOperationException($"Lari:RateLimiting:{key} must be true or false.");
    }

    private static int ReadPermit(IConfigurationSection section, string key, int fallback)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            || value is < 1 or > MaxPermitPerMinute)
        {
            throw new InvalidOperationException($"Lari:RateLimiting:{key} must be a whole number from 1 to {MaxPermitPerMinute}.");
        }

        return value;
    }
}
