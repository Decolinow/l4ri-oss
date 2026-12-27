namespace Lari.AI.Core.Identity.Auditing;

/// <summary>Where the current request came from.</summary>
/// <param name="SourceIp">Client address, after trusted proxies were taken into account.</param>
/// <param name="UserAgent">User agent header as sent.</param>
public sealed record SecurityAuditClient(string? SourceIp, string? UserAgent);

/// <summary>The origin of the request in progress, set by the web host and read by code that writes audit entries.</summary>
public static class SecurityAuditOrigin
{
    private static readonly AsyncLocal<SecurityAuditClient?> Ambient = new();

    /// <summary>The origin of the request in progress; null outside a request.</summary>
    public static SecurityAuditClient? Current
    {
        get => Ambient.Value;
        set => Ambient.Value = value;
    }
}
