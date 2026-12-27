using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Storage.Configuration;

/// <summary>How the access grant is produced.</summary>
public enum UserMediaAccessPreference
{
    /// <summary>The provider's signed URL when it can sign one, else a host token.</summary>
    Auto,

    /// <summary>Always a host token, so every delivery carries the host's security headers.</summary>
    Host,
}

/// <summary>
/// The <c>Lari:UserMedia:*</c> settings of the per-user media store. <see cref="FromConfiguration"/> validates every value and
/// throws <see cref="InvalidOperationException"/> naming the key.
/// </summary>
public sealed class UserMediaOptions
{
    /// <summary>The longest tombstone retention, and the default: removed records stay this long.</summary>
    public static readonly TimeSpan DefaultTombstoneRetention = TimeSpan.FromDays(30);

    /// <summary>Days an item is readable (<c>Lari:UserMedia:RetentionDays</c>, 1 to 30, default 7).</summary>
    public int RetentionDays { get; init; } = 7;

    /// <summary>
    /// Retention days of the tenants that differ from <see cref="RetentionDays"/>
    /// (<c>Lari:UserMedia:TenantRetentionDays:{tenantId}</c>, 1 to 30).
    /// </summary>
    public IReadOnlyDictionary<string, int> TenantRetentionDays { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>How long a new item of the tenant is readable.</summary>
    public TimeSpan RetentionFor(string tenantId)
        => TimeSpan.FromDays(TenantRetentionDays.TryGetValue(tenantId, out var days) ? days : RetentionDays);

    /// <summary>Bytes one user may hold (<c>MaxBytesPerUser</c>, default 500 MB).</summary>
    public long MaxBytesPerUser { get; init; } = 500L * 1024 * 1024;

    /// <summary>Items one user may hold (<c>MaxItemsPerUser</c>, default 50).</summary>
    public int MaxItemsPerUser { get; init; } = 50;

    /// <summary>The largest image the upload route accepts (<c>MaxImageBytes</c>, default 10 MB); read by the upload route, not by the store.</summary>
    public long MaxImageBytes { get; init; } = 10L * 1024 * 1024;

    /// <summary>Seconds an access grant lasts (<c>AccessTtlSeconds</c>, 10 to 3600, default 300).</summary>
    public int AccessTtlSeconds { get; init; } = 300;

    /// <summary>Whether a provider URL may be used (<c>AccessMode</c>: <c>auto</c> or <c>host</c>).</summary>
    public UserMediaAccessPreference AccessMode { get; init; } = UserMediaAccessPreference.Auto;

    /// <summary>Minutes between sweeper passes (<c>ExpiryIntervalMinutes</c>, 1 to 1440, default 60).</summary>
    public int ExpiryIntervalMinutes { get; init; } = 60;

    /// <summary>Page size of the sweeper (<c>ExpiryBatchSize</c>, 1 to 1000, default 100).</summary>
    public int ExpiryBatchSize { get; init; } = 100;

    /// <summary>How long a tombstone stays in the index. Fixed at 30 days.</summary>
    public TimeSpan TombstoneRetention => DefaultTombstoneRetention;

    /// <summary>The retention as a time span.</summary>
    public TimeSpan Retention => TimeSpan.FromDays(RetentionDays);

    /// <summary>The access grant lifetime as a time span.</summary>
    public TimeSpan AccessTtl => TimeSpan.FromSeconds(AccessTtlSeconds);

    /// <summary>Reads and validates <c>Lari:UserMedia:*</c>. Missing values take the defaults.</summary>
    public static UserMediaOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var defaults = new UserMediaOptions();
        return new UserMediaOptions
        {
            RetentionDays = ReadInt(configuration, "RetentionDays", defaults.RetentionDays, 1, 30),
            TenantRetentionDays = configuration.GetSection("Lari:UserMedia:TenantRetentionDays").GetChildren()
                .ToDictionary(
                    tenant => tenant.Key,
                    tenant => ReadInt(configuration, $"TenantRetentionDays:{tenant.Key}", defaults.RetentionDays, 1, 30),
                    StringComparer.Ordinal),
            MaxBytesPerUser = ReadLong(configuration, "MaxBytesPerUser", defaults.MaxBytesPerUser, 1, long.MaxValue),
            MaxItemsPerUser = ReadInt(configuration, "MaxItemsPerUser", defaults.MaxItemsPerUser, 1, int.MaxValue),
            MaxImageBytes = ReadLong(configuration, "MaxImageBytes", defaults.MaxImageBytes, 1, long.MaxValue),
            AccessTtlSeconds = ReadInt(configuration, "AccessTtlSeconds", defaults.AccessTtlSeconds, 10, 3600),
            AccessMode = ReadAccessMode(configuration),
            ExpiryIntervalMinutes = ReadInt(configuration, "ExpiryIntervalMinutes", defaults.ExpiryIntervalMinutes, 1, 1440),
            ExpiryBatchSize = ReadInt(configuration, "ExpiryBatchSize", defaults.ExpiryBatchSize, 1, 1000),
        };
    }

    private static int ReadInt(IConfiguration configuration, string name, int fallback, int min, int max)
    {
        var raw = configuration[$"Lari:UserMedia:{name}"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
        {
            throw new InvalidOperationException($"Lari:UserMedia:{name} must be a whole number from {min} to {max}.");
        }

        return value;
    }

    private static long ReadLong(IConfiguration configuration, string name, long fallback, long min, long max)
    {
        var raw = configuration[$"Lari:UserMedia:{name}"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
        {
            throw new InvalidOperationException($"Lari:UserMedia:{name} must be a whole number of at least {min}.");
        }

        return value;
    }

    private static UserMediaAccessPreference ReadAccessMode(IConfiguration configuration)
    {
        var raw = configuration["Lari:UserMedia:AccessMode"];
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return UserMediaAccessPreference.Auto;
        }

        if (raw.Trim().Equals("host", StringComparison.OrdinalIgnoreCase))
        {
            return UserMediaAccessPreference.Host;
        }

        throw new InvalidOperationException("Lari:UserMedia:AccessMode must be 'auto' or 'host'.");
    }
}
