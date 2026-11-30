namespace Lari.AI.Core.Identity.Caching;

/// <summary>Where the effective access of a user is cached (<c>Lari:Access:Cache:Mode</c>).</summary>
public enum AccessCacheMode
{
    /// <summary><c>redis</c> when the host has Redis, else <c>process</c>. The default.</summary>
    Auto,

    /// <summary>Every request reads the stores.</summary>
    Off,

    /// <summary>An in-process cache only, invalidated synchronously: correct on a single node, not across replicas.</summary>
    Process,

    /// <summary>An in-process cache over a Redis cache with a per-tenant epoch, invalidated across replicas.</summary>
    Redis
}

/// <summary>The settings of the access cache (<c>Lari:Access:Cache</c>), validated as a whole so a wrong value stops the start and names every problem.</summary>
public sealed class AccessCacheOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Lari:Access:Cache";

    /// <summary>Where the effective access is cached. Defaults to <see cref="AccessCacheMode.Auto"/>.</summary>
    public AccessCacheMode Mode { get; set; } = AccessCacheMode.Auto;

    /// <summary>Lifetime of a Redis entry (5 to 300 seconds); the upper bound of the double-fault window.</summary>
    public int L2TtlSeconds { get; set; } = 30;

    /// <summary>Lifetime of an in-process entry (0 to 30 seconds); 0 turns the in-process layer off.</summary>
    public int L1TtlSeconds { get; set; } = 5;

    /// <summary>Size bound of the in-process cache (100 to 200000 entries).</summary>
    public int L1MaxEntries { get; set; } = 10_000;

    /// <summary>Per-call bound of a Redis call (20 to 2000 ms); a slower Redis counts as down for that call.</summary>
    public int RedisTimeoutMilliseconds { get; set; } = 150;

    /// <summary>After a Redis failure no call asks Redis for this long (1 to 120 seconds).</summary>
    public int CircuitOpenSeconds { get; set; } = 10;

    /// <summary>True: the in-process layer is off and an access change fails when the shared layer cannot take the invalidation.</summary>
    public bool Strict { get; set; }

    /// <summary><see cref="L2TtlSeconds"/> as a time span.</summary>
    public TimeSpan L2Ttl => TimeSpan.FromSeconds(L2TtlSeconds);

    /// <summary><see cref="L1TtlSeconds"/> as a time span; zero when <see cref="Strict"/> is set.</summary>
    public TimeSpan L1Ttl => Strict ? TimeSpan.Zero : TimeSpan.FromSeconds(L1TtlSeconds);

    /// <summary><see cref="RedisTimeoutMilliseconds"/> as a time span.</summary>
    public TimeSpan RedisTimeout => TimeSpan.FromMilliseconds(RedisTimeoutMilliseconds);

    /// <summary><see cref="CircuitOpenSeconds"/> as a time span.</summary>
    public TimeSpan CircuitOpen => TimeSpan.FromSeconds(CircuitOpenSeconds);

    /// <summary>
    /// The mode that runs: <c>auto</c> is <c>redis</c> with Redis and <c>process</c> without (a single instance without Redis
    /// still gets the cache; <c>off</c> is the explicit way to disable it). <c>redis</c> without a Redis connection string is a configuration error.
    /// </summary>
    public AccessCacheMode Resolve(bool hasRedis)
    {
        switch (Mode)
        {
            case AccessCacheMode.Auto:
                return hasRedis ? AccessCacheMode.Redis : AccessCacheMode.Process;
            case AccessCacheMode.Redis when !hasRedis:
                throw new InvalidOperationException(
                    $"{SectionName}:Mode is 'redis' but ConnectionStrings:Redis is not configured: set ConnectionStrings:Redis, or set {SectionName}:Mode to 'auto', 'process' or 'off'.");
            default:
                return Mode;
        }
    }

    /// <summary>Throws one <see cref="InvalidOperationException"/> that lists every out-of-range value.</summary>
    public void Validate()
    {
        var problems = new List<string>();
        Check(L2TtlSeconds, 5, 300, nameof(L2TtlSeconds));
        Check(L1TtlSeconds, 0, 30, nameof(L1TtlSeconds));
        Check(L1MaxEntries, 100, 200_000, nameof(L1MaxEntries));
        Check(RedisTimeoutMilliseconds, 20, 2000, nameof(RedisTimeoutMilliseconds));
        Check(CircuitOpenSeconds, 1, 120, nameof(CircuitOpenSeconds));
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Invalid {SectionName}: {string.Join("; ", problems)}.");
        }

        void Check(int value, int min, int max, string name)
        {
            if (value < min || value > max)
            {
                problems.Add($"{SectionName}:{name} is {value}, allowed {min} to {max}");
            }
        }
    }
}
