using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>Where the budget holds of calls in flight are kept (<c>Lari:Billing:Holds:Mode</c>).</summary>
public enum BudgetHoldStoreMode
{
    /// <summary><c>redis</c> when a Redis connection and a durable provider are configured, <c>durable</c> when only the provider is, otherwise <c>local</c>.</summary>
    Auto = 0,

    /// <summary>The holds of this process only (the old behaviour; refused by the replicated-mode validator).</summary>
    Local = 1,

    /// <summary>The atomic hold store of the durable provider (MongoDB or PostgreSQL).</summary>
    Durable = 2,

    /// <summary>A Redis layer in front of the durable store, reconciled with it.</summary>
    Redis = 3,
}

/// <summary>
/// Settings of the budget hold store, read from <c>Lari:Billing:Holds</c> (environment <c>Lari__Billing__Holds__*</c>). A value outside its
/// range is a configuration error that stops the host at startup, with the key in the message.
/// </summary>
public sealed class BudgetHoldOptions
{
    /// <summary>Configuration section name.</summary>
    public const string ConfigurationSection = "Lari:Billing:Holds";

    /// <summary>Where the holds live. Default <see cref="BudgetHoldStoreMode.Auto"/>.</summary>
    public BudgetHoldStoreMode Mode { get; set; } = BudgetHoldStoreMode.Auto;

    /// <summary>How long a hold lives when nobody releases it (1 minute to 6 hours). Default 15 minutes.</summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How long a hold is kept after its call when the ledger row went to the outbox (1 minute to 1 hour). Default 10 minutes.</summary>
    public TimeSpan OutboxHold { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The deadline of one call to the shared hold store before the host serves the call from the next layer (20 ms to 5 s). Default 250 ms.</summary>
    public TimeSpan StoreTimeout { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How often the Redis layer applies its queued holds and releases to the durable store (100 ms to 30 s). Default 1 second.</summary>
    public TimeSpan RedisFlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How often the Redis layer is reconciled with the durable store (10 seconds to 1 hour). Default 1 minute.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most live holds one tenant keeps (100 to 100,000). Beyond it a call is refused as budget exceeded. Default 5,000.</summary>
    public int MaxPerTenant { get; set; } = 5_000;

    /// <summary>
    /// The share of a limit (0 to 50 percent) under which the headroom left after a hold makes the service read the committed usage once
    /// more, to catch usage another replica committed between the first read and the hold. Default 10.
    /// </summary>
    public int VerifyBandPercent { get; set; } = 10;

    /// <summary>
    /// Binds the <c>Lari:Billing:Holds</c> section and validates it; the defaults when the configuration is <c>null</c>.
    /// </summary>
    public static BudgetHoldOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new BudgetHoldOptions();
        if (configuration is null)
        {
            return options.Validate();
        }

        var mode = configuration[$"{ConfigurationSection}:Mode"];
        if (!string.IsNullOrWhiteSpace(mode))
        {
            if (!Enum.TryParse<BudgetHoldStoreMode>(mode.Trim(), ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                throw new InvalidOperationException($"{ConfigurationSection}:Mode must be one of auto, local, durable or redis, but is '{mode}'.");
            }

            options.Mode = parsed;
        }

        options.Ttl = ReadSpan(configuration, "Ttl", options.Ttl);
        options.OutboxHold = ReadSpan(configuration, "OutboxHold", options.OutboxHold);
        options.StoreTimeout = ReadSpan(configuration, "StoreTimeout", options.StoreTimeout);
        options.RedisFlushInterval = ReadSpan(configuration, "RedisFlushInterval", options.RedisFlushInterval);
        options.ReconcileInterval = ReadSpan(configuration, "ReconcileInterval", options.ReconcileInterval);
        options.MaxPerTenant = ReadInt(configuration, "MaxPerTenant", options.MaxPerTenant);
        options.VerifyBandPercent = ReadInt(configuration, "VerifyBandPercent", options.VerifyBandPercent);
        return options.Validate();
    }

    /// <summary>
    /// Throws when a value is outside its range (for example <c>Ttl</c> must be from 1 minute to 6 hours); returns the options.
    /// </summary>
    public BudgetHoldOptions Validate()
    {
        Range("Ttl", Ttl, TimeSpan.FromMinutes(1), TimeSpan.FromHours(6));
        Range("OutboxHold", OutboxHold, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        Range("StoreTimeout", StoreTimeout, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5));
        Range("RedisFlushInterval", RedisFlushInterval, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30));
        Range("ReconcileInterval", ReconcileInterval, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1));
        Range("MaxPerTenant", MaxPerTenant, 100, 100_000);
        Range("VerifyBandPercent", VerifyBandPercent, 0, 50);
        return this;
    }

    /// <summary>
    /// The mode that applies once the host knows what it has: <see cref="BudgetHoldStoreMode.Auto"/> becomes <c>redis</c> with a Redis connection
    /// and a durable provider, <c>durable</c> with only the provider, otherwise <c>local</c>. An explicit <c>redis</c> or <c>durable</c> needs the
    /// provider (and <c>redis</c> the connection), otherwise the start fails naming both keys.
    /// </summary>
    public BudgetHoldStoreMode Resolve(bool hasDurableProvider, bool hasRedis)
    {
        switch (Mode)
        {
            case BudgetHoldStoreMode.Auto:
                return hasDurableProvider ? (hasRedis ? BudgetHoldStoreMode.Redis : BudgetHoldStoreMode.Durable) : BudgetHoldStoreMode.Local;
            case BudgetHoldStoreMode.Durable when !hasDurableProvider:
            case BudgetHoldStoreMode.Redis when !hasDurableProvider || !hasRedis:
                throw new InvalidOperationException(
                    $"{ConfigurationSection}:Mode is '{Mode.ToString().ToLowerInvariant()}', which needs a durable persistence provider "
                    + "(Lari:Persistence:Provider mongodb or postgresql)"
                    + (Mode == BudgetHoldStoreMode.Redis ? " and a Redis connection (ConnectionStrings:Redis)" : string.Empty)
                    + ". Set them, or set the mode to local for a single process.");
            default:
                return Mode;
        }
    }

    private static void Range(string key, TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value < min || value > max)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be between {min} and {max}, but is {value}.");
        }
    }

    private static void Range(string key, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be between {min} and {max}, but is {value}.");
        }
    }

    private static TimeSpan ReadSpan(IConfiguration configuration, string key, TimeSpan fallback)
    {
        var text = configuration[$"{ConfigurationSection}:{key}"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        if (!TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be a time span such as 00:15:00, but is '{text}'.");
        }

        return value;
    }

    private static int ReadInt(IConfiguration configuration, string key, int fallback)
    {
        var text = configuration[$"{ConfigurationSection}:{key}"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be a whole number, but is '{text}'.");
        }

        return value;
    }
}
