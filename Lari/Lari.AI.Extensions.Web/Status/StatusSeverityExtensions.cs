using Lari.AI.Core.Status.Domain;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>Conversion of <see cref="StatusSeverity"/> to the words used on the wire.</summary>
public static class StatusSeverityExtensions
{
    /// <summary>The lower-case word the API and the frontend use: ok, amber, red or unknown.</summary>
    public static string ToWire(this StatusSeverity severity) => severity switch
    {
        StatusSeverity.Ok => "ok",
        StatusSeverity.Amber => "amber",
        StatusSeverity.Red => "red",
        _ => "unknown"
    };
}
