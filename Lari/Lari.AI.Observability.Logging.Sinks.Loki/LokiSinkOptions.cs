using System.Globalization;
using Lari.AI.Observability.Logging.Naming;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>What happens to an event when the bounded queue is full.</summary>
public enum LokiDropPolicy
{
    /// <summary>The incoming event is dropped (default).</summary>
    DropNewest = 0,

    /// <summary>The oldest queued event is dropped to make room.</summary>
    DropOldest = 1,
}

/// <summary>Compression of the push body.</summary>
public enum LokiCompression
{
    /// <summary>Compress the push body with gzip.</summary>
    Gzip = 0,
    /// <summary>Send the push body as it is.</summary>
    None = 1,
}

/// <summary>Authentication scheme sent to Loki.</summary>
public enum LokiAuthScheme
{
    /// <summary>No authentication.</summary>
    None = 0,
    /// <summary>HTTP basic authentication.</summary>
    Basic = 1,
    /// <summary>Bearer token.</summary>
    Bearer = 2,
}

/// <summary>
/// Options of the direct Loki sink, read from <c>Logging:Loki:*</c>. Validation
/// fails fast with a message that names the key and never prints its value.
/// </summary>
public sealed class LokiSinkOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Logging:Loki";
    /// <summary>Most index labels allowed.</summary>
    public const int MaxLabelCount = 8;
    /// <summary>Path appended to the Loki URL for pushes.</summary>
    public const string PushPath = "/loki/api/v1/push";
    /// <summary>Labels used when none are configured: service name, environment and level.</summary>
    public static readonly string[] DefaultLabels = ["service_name", "deployment_environment", "level"];

    /// <summary>False disables the sink even when a URL is set (<c>Enabled</c>, default true when <c>Url</c> is set).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Base URL of Loki, for example <c>http://loki:3100</c> (<c>Url</c>).</summary>
    public Uri? Url { get; set; }

    /// <summary>Static <c>X-Scope-OrgID</c> sent with every push (<c>TenantId</c>), off by default.</summary>
    public string? TenantId { get; set; }

    /// <summary>Allow-listed index labels, at most <see cref="MaxLabelCount"/> (<c>Labels</c>).</summary>
    public IList<string> Labels { get; set; } = new List<string>(DefaultLabels);

    /// <summary>Send <c>trace_id</c>, <c>tenant_id</c> and similar fields as structured metadata (<c>StructuredMetadata</c>).</summary>
    public bool StructuredMetadata { get; set; } = true;

    /// <summary>Naming of the JSON body keys: <c>SnakeCase</c> (default) or <c>Preserve</c> (<c>PropertyNames</c>).</summary>
    public LogPropertyNames PropertyNames { get; set; } = LogPropertyNames.SnakeCase;

    /// <summary>
    /// Repeat <c>service.version</c> and <c>deployment.environment</c> in every JSON body (<c>IncludeResourceFields</c>, default false:
    /// the environment is the <c>deployment_environment</c> label and the version belongs to the resource, not to each line).
    /// </summary>
    public bool IncludeResourceFields { get; set; }

    /// <summary>Most events kept in the queue (<c>QueueMaxEvents</c>). Default 10,000.</summary>
    public int QueueMaxEvents { get; set; } = 10_000;

    /// <summary>Most bytes kept in the queue (<c>QueueMaxBytes</c>). Default 16 MiB.</summary>
    public long QueueMaxBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>
    /// What is dropped when the queue is full (<c>DropPolicy</c>). Default <see cref="LokiDropPolicy.DropNewest"/>.
    /// </summary>
    public LokiDropPolicy DropPolicy { get; set; } = LokiDropPolicy.DropNewest;

    /// <summary>Most events in one push (<c>BatchMaxEvents</c>). Default 1,000.</summary>
    public int BatchMaxEvents { get; set; } = 1_000;

    /// <summary>Most bytes in one push (<c>BatchMaxBytes</c>). Default 1 MiB.</summary>
    public long BatchMaxBytes { get; set; } = 1024L * 1024;

    /// <summary>Longest wait before a batch is pushed (<c>BatchMaxWait</c>). Default 2 seconds.</summary>
    public TimeSpan BatchMaxWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Longest log line pushed, in UTF-8 bytes (<c>MaxLineBytes</c>, default 8 KiB).</summary>
    public int MaxLineBytes { get; set; } = 8 * 1024;

    /// <summary>Deadline of the flush on shutdown (<c>ShutdownTimeout</c>, default 5 s).</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Timeout of one push request (<c>RequestTimeout</c>, default 10 s).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Value of the <c>service_name</c> label when an event carries no <c>Application</c> property.</summary>
    public string? ServiceName { get; set; }

    /// <summary>Value of the <c>deployment_environment</c> label.</summary>
    public string? Environment { get; set; }


    /// <summary>Body compression (<c>Compression</c>, default gzip).</summary>
    public LokiCompression Compression { get; set; } = LokiCompression.Gzip;

    /// <summary>Total push attempts per batch, first attempt included (<c>Retry:MaxAttempts</c>, default 5).</summary>
    public int RetryMaxAttempts { get; set; } = 5;

    /// <summary>First backoff delay (<c>Retry:InitialDelay</c>, default 1 s); doubles per attempt.</summary>
    public TimeSpan RetryInitialDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Backoff ceiling (<c>Retry:MaxDelay</c>, default 30 s).</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary><c>none</c> (default), <c>basic</c> or <c>bearer</c> (<c>Auth:Scheme</c>).</summary>
    public LokiAuthScheme AuthScheme { get; set; } = LokiAuthScheme.None;

    /// <summary>NAME of the secret holding the credential (<c>Auth:SecretName</c>); never the credential itself.</summary>
    public string? AuthSecretName { get; set; }

    /// <summary>NAME of the secret holding a PEM CA bundle to trust (<c>Tls:CaSecretName</c>); certificate validation is never disabled.</summary>
    public string? TlsCaSecretName { get; set; }

    /// <summary>Whether the sink is enabled and has a URL.</summary>
    public bool IsConfigured => Enabled && Url is not null;

    /// <summary>
    /// Reads the options from the <c>Logging:Loki</c> section and validates them. Throws <see cref="InvalidOperationException"/> naming the key of an invalid value.
    /// </summary>
    public static LokiSinkOptions FromConfiguration(IConfiguration configuration, string? serviceName = null, string? environment = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        var options = new LokiSinkOptions
        {
            ServiceName = serviceName,
            Environment = environment ?? NullIfBlank(configuration["Lari:Observability:Environment"]),
            TenantId = NullIfBlank(section["TenantId"]),
        };

        options.Enabled = ReadBool(section, "Enabled", true);
        options.StructuredMetadata = ReadBool(section, "StructuredMetadata", true);
        options.IncludeResourceFields = ReadBool(section, "IncludeResourceFields", false);
        options.PropertyNames = LogPropertyNamesParser.Parse(section["PropertyNames"], $"{SectionName}:PropertyNames");

        var url = NullIfBlank(section["Url"]);
        if (url is not null)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrEmpty(uri.Host))
            {
                throw new InvalidOperationException($"{SectionName}:Url must be an absolute http or https URL.");
            }

            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                throw new InvalidOperationException(
                    $"{SectionName}:Url must not contain credentials. Provide credentials through the secret mechanism of the host.");
            }

            options.Url = uri;
        }

        var labels = ReadList(section.GetSection("Labels"));
        if (labels.Count > 0) options.Labels = labels;

        options.QueueMaxEvents = ReadInt(section, "Queue:MaxEvents", options.QueueMaxEvents);
        options.QueueMaxBytes = ReadSize(section, "Queue:MaxBytes", options.QueueMaxBytes);
        options.DropPolicy = ReadEnum(section, "Queue:DropPolicy", options.DropPolicy);
        options.BatchMaxEvents = ReadInt(section, "Batch:MaxEvents", options.BatchMaxEvents);
        options.BatchMaxBytes = ReadSize(section, "Batch:MaxBytes", options.BatchMaxBytes);
        options.BatchMaxWait = ReadDuration(section, "Batch:MaxWait", options.BatchMaxWait);
        options.MaxLineBytes = ReadInt(section, "MaxLineBytes", options.MaxLineBytes);
        options.ShutdownTimeout = ReadDuration(section, "ShutdownTimeout", options.ShutdownTimeout);
        options.RequestTimeout = ReadDuration(section, "RequestTimeout", options.RequestTimeout);
        options.Compression = ReadEnum(section, "Compression", options.Compression);
        options.RetryMaxAttempts = ReadInt(section, "Retry:MaxAttempts", options.RetryMaxAttempts);
        options.RetryInitialDelay = ReadDuration(section, "Retry:InitialDelay", options.RetryInitialDelay);
        options.RetryMaxDelay = ReadDuration(section, "Retry:MaxDelay", options.RetryMaxDelay);
        options.AuthScheme = ReadEnum(section, "Auth:Scheme", options.AuthScheme);
        options.AuthSecretName = NullIfBlank(section["Auth:SecretName"]);
        options.TlsCaSecretName = NullIfBlank(section["Tls:CaSecretName"]);

        options.Validate();
        return options;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the key when a value is invalid.</summary>
    public void Validate()
    {
        if (Labels.Count == 0)
            throw new InvalidOperationException($"{SectionName}:Labels must contain at least one label.");

        var sanitized = LokiLabelPolicy.SanitizeNames(Labels);
        if (sanitized.Count > MaxLabelCount)
        {
            throw new InvalidOperationException(
                $"{SectionName}:Labels allows at most {MaxLabelCount} labels but {sanitized.Count} were configured.");
        }

        Positive(QueueMaxEvents, "Queue:MaxEvents");
        Positive(QueueMaxBytes, "Queue:MaxBytes");
        Positive(BatchMaxEvents, "Batch:MaxEvents");
        Positive(BatchMaxBytes, "Batch:MaxBytes");
        Positive(BatchMaxWait, "Batch:MaxWait");
        Positive(MaxLineBytes, "MaxLineBytes");
        Positive(ShutdownTimeout, "ShutdownTimeout");
        Positive(RequestTimeout, "RequestTimeout");
        Positive(RetryMaxAttempts, "Retry:MaxAttempts");
        Positive(RetryInitialDelay, "Retry:InitialDelay");
        Positive(RetryMaxDelay, "Retry:MaxDelay");
        if (RetryMaxAttempts > 20)
            throw new InvalidOperationException($"{SectionName}:Retry:MaxAttempts must not exceed 20.");
        if (RetryInitialDelay > RetryMaxDelay)
            throw new InvalidOperationException($"{SectionName}:Retry:InitialDelay must not exceed {SectionName}:Retry:MaxDelay.");

        if (AuthScheme != LokiAuthScheme.None && string.IsNullOrWhiteSpace(AuthSecretName))
            throw new InvalidOperationException($"{SectionName}:Auth:SecretName is required when {SectionName}:Auth:Scheme is not 'None'.");
        ValidateSecretName(AuthSecretName, "Auth:SecretName");
        ValidateSecretName(TlsCaSecretName, "Tls:CaSecretName");

        if (MaxLineBytes < 256)
            throw new InvalidOperationException($"{SectionName}:MaxLineBytes must be at least 256.");
        if (BatchMaxEvents > QueueMaxEvents)
            throw new InvalidOperationException($"{SectionName}:Batch:MaxEvents must not exceed {SectionName}:Queue:MaxEvents.");
        if (BatchMaxBytes > QueueMaxBytes)
            throw new InvalidOperationException($"{SectionName}:Batch:MaxBytes must not exceed {SectionName}:Queue:MaxBytes.");
    }

    internal Uri PushUri
    {
        get
        {
            var url = Url ?? throw new InvalidOperationException($"{SectionName}:Url is required.");
            var builder = new UriBuilder(url);
            builder.Path = builder.Path.TrimEnd('/') + PushPath;
            return builder.Uri;
        }
    }

    private static void ValidateSecretName(string? name, string key)
    {
        if (name is null) return;
        if (name.Length > 128 || !name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':' or '/'))
        {
            throw new InvalidOperationException(
                $"{SectionName}:{key} must be the NAME of a secret (letters, digits, '_', '-', '.', ':' or '/'), never the secret value.");
        }
    }
    private static void Positive(long value, string key)
    {
        if (value <= 0) throw new InvalidOperationException($"{SectionName}:{key} must be positive.");
    }

    private static void Positive(TimeSpan value, string key)
    {
        if (value <= TimeSpan.Zero) throw new InvalidOperationException($"{SectionName}:{key} must be positive.");
    }

    private static bool ReadBool(IConfigurationSection section, string key, bool defaultValue)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        if (!bool.TryParse(raw, out var parsed))
            throw new InvalidOperationException($"{SectionName}:{key} must be 'true' or 'false'.");
        return parsed;
    }

    private static int ReadInt(IConfigurationSection section, string key, int defaultValue)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            throw new InvalidOperationException($"{SectionName}:{key} must be an integer.");
        return parsed;
    }

    private static T ReadEnum<T>(IConfigurationSection section, string key, T defaultValue) where T : struct, Enum
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        if (!Enum.TryParse<T>(raw, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new InvalidOperationException($"{SectionName}:{key} has an unsupported value.");
        return parsed;
    }

    internal static long ReadSize(IConfigurationSection section, string key, long defaultValue)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        if (!TryParseSize(raw, out var parsed))
            throw new InvalidOperationException($"{SectionName}:{key} must be a size such as 1048576, 1MiB or 16 MiB.");
        return parsed;
    }

    internal static bool TryParseSize(string raw, out long bytes)
    {
        var text = raw.Trim().Replace(" ", string.Empty, StringComparison.Ordinal);
        (string Suffix, long Factor)[] units =
        [
            ("kib", 1024L), ("mib", 1024L * 1024), ("gib", 1024L * 1024 * 1024),
            ("kb", 1000L), ("mb", 1000L * 1000), ("gb", 1000L * 1000 * 1000), ("b", 1L),
        ];

        foreach (var (suffix, factor) in units)
        {
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && long.TryParse(text[..^suffix.Length], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            {
                bytes = number * factor;
                return true;
            }
        }

        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes);
    }

    internal static TimeSpan ReadDuration(IConfigurationSection section, string key, TimeSpan defaultValue)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        if (!TryParseDuration(raw, out var parsed))
            throw new InvalidOperationException($"{SectionName}:{key} must be a duration such as 00:00:02, 2s, 500ms or 1m.");
        return parsed;
    }

    internal static bool TryParseDuration(string raw, out TimeSpan duration)
    {
        var text = raw.Trim().Replace(" ", string.Empty, StringComparison.Ordinal);
        (string Suffix, double Seconds)[] units = [("ms", 0.001), ("s", 1), ("m", 60), ("h", 3600)];
        foreach (var (suffix, seconds) in units)
        {
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && double.TryParse(text[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && number >= 0)
            {
                duration = TimeSpan.FromSeconds(number * seconds);
                return true;
            }
        }

        return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out duration);
    }

    internal static IList<string> ReadList(IConfigurationSection section)
    {
        var values = new List<string>();
        if (!string.IsNullOrWhiteSpace(section.Value))
            values.AddRange(section.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        foreach (var child in section.GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value)) values.Add(child.Value.Trim());
        }

        return values;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
