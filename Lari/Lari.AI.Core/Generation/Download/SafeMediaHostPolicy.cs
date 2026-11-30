namespace Lari.AI.Core.Generation.Download;

/// <summary>
/// Host-operator rules for the download hosts of a provider. The operator lists the hosts in host configuration; a
/// tenant may narrow that list (an entry that is the host itself or a subdomain of it) but never widen it.
/// </summary>
public static class SafeMediaHostPolicy
{
    /// <summary>
    /// Reads a host list from a comma-separated value and indexed children (both may be present). Blank entries are skipped.
    /// </summary>
    public static IReadOnlyList<string> Parse(string? commaSeparated, IEnumerable<string?>? indexedValues = null)
    {
        var values = new List<string>();
        if (!string.IsNullOrWhiteSpace(commaSeparated))
        {
            values.AddRange(commaSeparated.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        if (indexedValues is not null)
        {
            values.AddRange(indexedValues.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim()));
        }

        return values;
    }

    /// <summary>
    /// Returns the hosts a client may download from: the operator list when the tenant names none, otherwise only the
    /// tenant entries that fall inside the operator list. A tenant that names only hosts outside it gets an empty list,
    /// so every download is refused.
    /// </summary>
    public static IReadOnlyList<string> Narrow(IReadOnlyList<string> operatorHosts, IReadOnlyList<string>? tenantHosts)
    {
        ArgumentNullException.ThrowIfNull(operatorHosts);
        if (tenantHosts is null || tenantHosts.Count == 0)
        {
            return operatorHosts;
        }

        return tenantHosts
            .Select(entry => entry.Trim().TrimStart('.'))
            .Where(entry => entry.Length > 0 && operatorHosts.Any(host => IsWithin(entry, host)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsWithin(string candidate, string operatorHost)
    {
        var host = operatorHost.Trim().TrimStart('.');
        return host.Length > 0
            && (string.Equals(candidate, host, StringComparison.OrdinalIgnoreCase)
                || candidate.EndsWith("." + host, StringComparison.OrdinalIgnoreCase));
    }
}
