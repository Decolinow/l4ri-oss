namespace Lari.AI.Observability.Hosting;

/// <summary>The remote log path of a host. Exactly one is active, never both.</summary>
public enum LogPath
{
    /// <summary>Console only; no remote log shipping is configured.</summary>
    None = 0,

    /// <summary>Path A: OTLP logs through Alloy or a Collector (primary in clusters).</summary>
    Otlp = 1,

    /// <summary>Path B: direct Loki push (fallback for hosts without a collector).</summary>
    Loki = 2,
}

/// <summary>Outcome of path selection: the active path and an optional warning to log once.</summary>
public sealed record LogPathSelection(LogPath Path, string? Warning)
{
    /// <summary>The warning logged when OTLP logs and the Loki sink are both configured; OTLP logs win.</summary>
    public const string BothConfiguredWarning =
        "Both OTLP logs (Lari:Observability:Otlp:Endpoint) and the direct Loki sink (Logging:Loki:Url) are configured. " +
        "OTLP logs are used and the Loki sink is not started; configure only one log path to silence this warning.";

    /// <summary>
    /// Selects the log path: none when observability is off, OTLP logs when they are configured (also when Loki is), Loki when only it is configured.
    /// </summary>
    public static LogPathSelection Select(LariObservabilityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled) return new LogPathSelection(LogPath.None, null);

        return (options.OtlpConfigured, options.LokiConfigured) switch
        {
            (true, true) => new LogPathSelection(LogPath.Otlp, BothConfiguredWarning),
            (true, false) => new LogPathSelection(LogPath.Otlp, null),
            (false, true) => new LogPathSelection(LogPath.Loki, null),
            _ => new LogPathSelection(LogPath.None, null),
        };
    }
}
