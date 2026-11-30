namespace Lari.AI.Storage.Domain;

/// <summary>
/// Validates the host-level storage layout settings (<c>BasePath</c> and
/// <c>TenantPrefix</c>). A failure names the setting so an operator can fix it
/// from the start-up error alone.
/// </summary>
public static class StorageLayoutValidator
{
    /// <summary>Longest accepted <c>BasePath</c>, in characters.</summary>
    public const int MaxBasePathLength = 200;

    /// <summary>
    /// Validates <paramref name="basePath"/> and returns its normalized form (no trailing slash; empty stays
    /// empty). <paramref name="settingName"/> is the configuration key used in the error message.
    /// </summary>
    public static string NormalizeBasePath(string? basePath, string settingName)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return string.Empty;
        }

        var value = basePath.Trim();
        if (value.Contains('\\'))
        {
            throw Invalid(settingName, "must use '/' as separator, not a backslash");
        }

        if (value.StartsWith('/'))
        {
            throw Invalid(settingName, "must be relative (no leading slash)");
        }

        value = value.TrimEnd('/');
        if (value.Length == 0)
        {
            throw Invalid(settingName, "must be relative (no leading slash)");
        }

        if (value.Length > MaxBasePathLength)
        {
            throw Invalid(settingName, $"must not be longer than {MaxBasePathLength} characters");
        }

        foreach (var segment in value.Split('/'))
        {
            if (segment.Length == 0)
            {
                throw Invalid(settingName, "must not contain an empty segment ('//')");
            }

            if (segment is "." or "..")
            {
                throw Invalid(settingName, $"must not contain the segment '{segment}'");
            }

            if (segment.EndsWith('.'))
            {
                throw Invalid(settingName, $"segment '{segment}' must not end with '.'");
            }

            foreach (var c in segment)
            {
                if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-'))
                {
                    throw Invalid(settingName, $"segment '{segment}' may only contain letters, digits, '.', '_' and '-'");
                }
            }
        }

        return value;
    }

    private static ArgumentException Invalid(string settingName, string reason)
        => new($"Invalid storage setting {settingName}: it {reason}.", settingName);
}
