using Lari.AI.Core.Webhooks;

namespace Lari.AI.Runtime.Webhooks;

/// <summary>Settings of outbound webhooks, read from <c>Lari:Webhooks</c>.</summary>
public sealed class WebhookOptions
{
    /// <summary>Configuration section name.</summary>
    public const string ConfigurationSection = "Lari:Webhooks";

    /// <summary>The most subscriptions one tenant may have. Default 20.</summary>
    public int MaxSubscriptionsPerTenant { get; set; } = 20;

    /// <summary>The largest body of one notice, in bytes. A larger event is not delivered. Default 256 KiB.</summary>
    public int MaxPayloadBytes { get; set; } = 256 * 1024;

    /// <summary>How long one attempt may take before it counts as failed. Default 10 seconds.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the delivery worker looks for due deliveries. Default 2 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How many due deliveries one pass takes. Default 20.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>How long a worker owns a delivery it took; a worker that dies lets it go after this. Default 2 minutes.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The most attempts kept in the log of one delivery. Default 20.</summary>
    public int MaxLoggedAttempts { get; set; } = 20;

    /// <summary>Allows an <c>http</c> address. Meant for development only; the default is https only.</summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>Reads <c>Lari:Webhooks</c>; a value that is missing keeps its default and one that is out of range stops the host with the key in the message.</summary>
    public static WebhookOptions FromConfiguration(Microsoft.Extensions.Configuration.IConfiguration? configuration)
    {
        var options = new WebhookOptions();
        var section = configuration?.GetSection(ConfigurationSection);
        if (section is null)
        {
            return options;
        }

        options.MaxSubscriptionsPerTenant = ReadInt(section, nameof(MaxSubscriptionsPerTenant), options.MaxSubscriptionsPerTenant, 1, 1000);
        options.MaxPayloadBytes = ReadInt(section, nameof(MaxPayloadBytes), options.MaxPayloadBytes, 1024, 4 * 1024 * 1024);
        options.BatchSize = ReadInt(section, nameof(BatchSize), options.BatchSize, 1, 500);
        options.RequestTimeout = TimeSpan.FromSeconds(ReadInt(section, "RequestTimeoutSeconds", (int)options.RequestTimeout.TotalSeconds, 1, 120));
        options.PollInterval = TimeSpan.FromSeconds(ReadInt(section, "PollIntervalSeconds", (int)options.PollInterval.TotalSeconds, 1, 300));
        options.AllowInsecureHttp = bool.TryParse(section[nameof(AllowInsecureHttp)], out var insecure) && insecure;
        return options;
    }

    private static int ReadInt(Microsoft.Extensions.Configuration.IConfigurationSection section, string key, int fallback, int min, int max)
    {
        var text = section[key];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        if (!int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) || value < min || value > max)
        {
            throw new InvalidOperationException($"{ConfigurationSection}:{key} must be a whole number from {min} to {max}, but is '{text}'.");
        }

        return value;
    }

    /// <summary>When the worker retries a failed delivery. Default <see cref="WebhookRetryPolicy.Default"/>.</summary>
    public WebhookRetryPolicy RetryPolicy { get; set; } = WebhookRetryPolicy.Default;
}
