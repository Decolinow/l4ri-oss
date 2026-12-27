using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Identity.Application;

/// <summary>
/// The accounts the host operator names as service accounts in <c>Authentication:ServiceAccountUserIds</c> (comma-separated user ids).
/// Host configuration only, so nobody can change it through the API; it describes an account and grants or removes nothing.
/// </summary>
internal static class ServiceAccounts
{
    internal const string ConfigurationKey = "Authentication:ServiceAccountUserIds";

    public static IReadOnlySet<string> Read(IConfiguration? configuration)
        => (configuration?[ConfigurationKey] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
