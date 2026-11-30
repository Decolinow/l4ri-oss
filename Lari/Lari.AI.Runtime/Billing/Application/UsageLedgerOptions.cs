using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Settings of the durable ledger writer, read from <c>Billing:Ledger</c> (environment <c>Billing__Ledger__*</c>). A value
/// outside its range is a configuration error that stops the host at startup, with the key in the message.
/// </summary>
public sealed class UsageLedgerOptions
{
    /// <summary>Configuration section name.</summary>
    public const string ConfigurationSection = "Billing:Ledger";

    /// <summary>How often a failed ledger write is retried before the row is parked in the outbox (0 to 10). Default 3.</summary>
    public int WriteRetries { get; set; } = 3;

    /// <summary>The first retry delay in milliseconds (10 to 5000); the delays are base, base x 5, base x 25 (200 ms, 1 s, 5 s). Default 200.</summary>
    public int RetryBaseDelayMs { get; set; } = 200;

    /// <summary>
    /// The outbox folder: absolute, or relative to the agent workspace root. Empty means <c>.lari-system/ledger-outbox</c> under
    /// the workspace root.
    /// </summary>
    public string? OutboxPath { get; set; }

    /// <summary>The most megabytes of parked rows one instance keeps (1 to 102400). A row over the cap is lost, visibly. Default 512.</summary>
    public int OutboxMaxMegabytes { get; set; } = 512;

    /// <summary>How often the replay service looks at the outbox, in seconds (5 to 3600). Default 30.</summary>
    public int OutboxReplayIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// Binds the <c>Billing:Ledger</c> section; the defaults when the configuration is <c>null</c>.
    /// </summary>
    public static UsageLedgerOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new UsageLedgerOptions();
        if (configuration is null)
        {
            return options.Validate();
        }

        options.WriteRetries = ReadInt(configuration, "WriteRetries", options.WriteRetries);
        options.RetryBaseDelayMs = ReadInt(configuration, "RetryBaseDelayMs", options.RetryBaseDelayMs);
        options.OutboxMaxMegabytes = ReadInt(configuration, "Outbox:MaxMegabytes", options.OutboxMaxMegabytes);
        options.OutboxReplayIntervalSeconds = ReadInt(configuration, "Outbox:ReplayIntervalSeconds", options.OutboxReplayIntervalSeconds);
        var path = configuration[$"{ConfigurationSection}:Outbox:Path"];
        options.OutboxPath = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        return options.Validate();
    }

    /// <summary>
    /// Throws when a value is outside its range (for example <c>WriteRetries</c> must be from 0 to 10); returns the options.
    /// </summary>
    public UsageLedgerOptions Validate()
    {
        Range(nameof(WriteRetries), WriteRetries, 0, 10, "WriteRetries");
        Range(nameof(RetryBaseDelayMs), RetryBaseDelayMs, 10, 5000, "RetryBaseDelayMs");
        Range(nameof(OutboxMaxMegabytes), OutboxMaxMegabytes, 1, 102400, "Outbox:MaxMegabytes");
        Range(nameof(OutboxReplayIntervalSeconds), OutboxReplayIntervalSeconds, 5, 3600, "Outbox:ReplayIntervalSeconds");
        return this;
    }

    private static void Range(string _, int value, int min, int max, string key)
    {
        if (value < min || value > max)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be between {min} and {max}, but is {value}.");
        }
    }

    private static int ReadInt(IConfiguration configuration, string key, int fallback)
    {
        var text = configuration[$"{ConfigurationSection}:{key}"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        if (!int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be a whole number, but is '{text}'.");
        }

        return value;
    }
}
