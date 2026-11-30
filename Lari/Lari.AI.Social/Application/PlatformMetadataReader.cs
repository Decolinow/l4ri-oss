using System.Globalization;
using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Application;

/// <summary>
/// Typed reads over <c>PublishableContent.PlatformMetadata</c>. A missing or malformed value is reported as null
/// (or an empty list) and never throws, so an unknown or damaged entry cannot stop a publish.
/// </summary>
public static class PlatformMetadataReader
{
    /// <summary>Returns the trimmed value, or null when the key is absent or blank.</summary>
    public static string? GetString(IReadOnlyDictionary<string, string>? metadata, string key)
    {
        if (metadata is null || !metadata.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    /// <summary>
    /// The selected social account: <c>socialAccountId</c> when it is present and not blank, otherwise the deprecated
    /// <c>channelAccountId</c>, otherwise null. <c>socialAccountId</c> wins when both are present.
    /// </summary>
    public static string? GetAccountId(IReadOnlyDictionary<string, string>? metadata)
        => GetString(metadata, PlatformMetadataKeys.AccountId)
           ?? GetString(metadata, PlatformMetadataKeys.LegacyAccountId);

    /// <summary>
    /// True when either account key is present, even with a blank value: the caller asked for account routing, so a
    /// blank value must not fall back to the host-level credential.
    /// </summary>
    public static bool HasAccountKey(IReadOnlyDictionary<string, string>? metadata)
        => metadata is not null
           && (metadata.ContainsKey(PlatformMetadataKeys.AccountId)
               || metadata.ContainsKey(PlatformMetadataKeys.LegacyAccountId));

    /// <summary>Parses <c>true</c> or <c>false</c> ignoring case; anything else is null.</summary>
    public static bool? GetBool(IReadOnlyDictionary<string, string>? metadata, string key)
        => bool.TryParse(GetString(metadata, key), out var value) ? value : null;

    /// <summary>Parses an integer with the invariant culture and no thousands separator.</summary>
    public static int? GetInt(IReadOnlyDictionary<string, string>? metadata, string key)
        => int.TryParse(
            GetString(metadata, key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    /// <summary>Splits a comma-separated value, trimming each entry and dropping empty ones.</summary>
    public static IReadOnlyList<string> GetList(IReadOnlyDictionary<string, string>? metadata, string key)
    {
        var raw = GetString(metadata, key);
        if (raw is null)
        {
            return [];
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>Parses an ISO 8601 instant with the invariant culture.</summary>
    public static DateTimeOffset? GetInstant(IReadOnlyDictionary<string, string>? metadata, string key)
        => DateTimeOffset.TryParse(
            GetString(metadata, key),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var value)
            ? value
            : null;
}
