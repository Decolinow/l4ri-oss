using System.Globalization;

namespace Lari.AI.Testing.Http;

/// <summary>
/// The outcome of the opt-in gate of a live contract test: either the test may run, or it is skipped with a reason.
/// The reason never contains the API key.
/// </summary>
public sealed record LiveContractGate(bool CanRun, string SkipReason);

/// <summary>
/// Settings of an opt-in live contract test against a real provider API. Everything comes from environment variables
/// named after the provider (for example <c>LARI_TEST_LIVE_FAL</c>): the switch, the API key (read by name, never
/// logged), a hard cost cap and a hard time cap. Without the switch, the key or a sufficient cost cap the test is
/// skipped, so live tests never run in normal CI.
/// </summary>
public sealed class LiveContractSettings
{
    /// <summary>Default cost cap in US dollars: tiny, so an expensive scenario is skipped until it is raised on purpose.</summary>
    public const decimal DefaultMaxCostUsd = 0.05m;

    /// <summary>Default wall-clock cap, in seconds, for one scenario.</summary>
    public const int DefaultMaxSeconds = 60;

    private readonly string? _apiKey;

    private LiveContractSettings(string provider, bool enabled, string? apiKey, decimal maxCostUsd, TimeSpan maxDuration)
    {
        Provider = provider;
        Enabled = enabled;
        _apiKey = apiKey;
        MaxCostUsd = maxCostUsd;
        MaxDuration = maxDuration;
    }

    /// <summary>The provider key, upper-cased with non-alphanumerics replaced by <c>_</c>.</summary>
    public string Provider { get; }

    /// <summary>True when <c>LARI_TEST_LIVE_&lt;PROVIDER&gt;</c> is exactly <c>1</c>.</summary>
    public bool Enabled { get; }

    /// <summary>The hard cost cap in US dollars.</summary>
    public decimal MaxCostUsd { get; }

    /// <summary>The hard wall-clock cap of one scenario.</summary>
    public TimeSpan MaxDuration { get; }

    /// <summary>The API key. Do not log it or put it in an assertion message.</summary>
    public string ApiKey => _apiKey ?? throw new InvalidOperationException(
        $"{ApiKeyVariable(Provider)} is not set.");

    /// <summary>The name of the switch variable.</summary>
    public static string EnableVariable(string provider) => $"LARI_TEST_LIVE_{Normalize(provider)}";

    /// <summary>The name of the API key variable.</summary>
    public static string ApiKeyVariable(string provider) => $"LARI_TEST_LIVE_{Normalize(provider)}_API_KEY";

    /// <summary>The name of the cost cap variable.</summary>
    public static string MaxCostVariable(string provider) => $"LARI_TEST_LIVE_{Normalize(provider)}_MAX_COST_USD";

    /// <summary>The name of the time cap variable.</summary>
    public static string MaxSecondsVariable(string provider) => $"LARI_TEST_LIVE_{Normalize(provider)}_MAX_SECONDS";

    /// <summary>Loads the settings from the process environment.</summary>
    public static LiveContractSettings FromEnvironment(string provider)
        => Load(provider, Environment.GetEnvironmentVariable);

    /// <summary>Loads the settings through <paramref name="readVariable"/>, so tests can supply a fake environment.</summary>
    public static LiveContractSettings Load(string provider, Func<string, string?> readVariable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(readVariable);
        var key = readVariable(ApiKeyVariable(provider));
        return new LiveContractSettings(
            Normalize(provider),
            readVariable(EnableVariable(provider)) == "1",
            string.IsNullOrWhiteSpace(key) ? null : key.Trim(),
            ParseCost(readVariable(MaxCostVariable(provider))),
            TimeSpan.FromSeconds(ParseSeconds(readVariable(MaxSecondsVariable(provider)))));
    }

    /// <summary>
    /// Decides whether a scenario whose worst-case cost is <paramref name="estimatedCostUsd"/> may run. Fails closed:
    /// not enabled, no key or an estimate above the cap means skip.
    /// </summary>
    public LiveContractGate Evaluate(decimal estimatedCostUsd)
    {
        if (!Enabled)
        {
            return new(false, $"Live contract test is opt-in: set {EnableVariable(Provider)}=1.");
        }

        if (_apiKey is null)
        {
            return new(false, $"Set {ApiKeyVariable(Provider)} to the provider API key.");
        }

        if (estimatedCostUsd > MaxCostUsd)
        {
            return new(
                false,
                $"The scenario can cost up to {estimatedCostUsd.ToString(CultureInfo.InvariantCulture)} USD, above the cap of "
                + $"{MaxCostUsd.ToString(CultureInfo.InvariantCulture)} USD; raise {MaxCostVariable(Provider)} to run it.");
        }

        return new(true, string.Empty);
    }

    /// <summary>Creates a token source that cancels after <see cref="MaxDuration"/>.</summary>
    public CancellationTokenSource CreateTimeLimit() => new(MaxDuration);

    /// <summary>Never prints the key.</summary>
    public override string ToString()
        => $"{Provider}: enabled={Enabled}, key={(_apiKey is null ? "missing" : "set")}, "
           + $"maxCostUsd={MaxCostUsd.ToString(CultureInfo.InvariantCulture)}, maxSeconds={MaxDuration.TotalSeconds}";

    private static string Normalize(string provider)
        => new(provider.Trim().ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

    private static decimal ParseCost(string? value)
        => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? parsed
            : DefaultMaxCostUsd;

    private static int ParseSeconds(string? value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : DefaultMaxSeconds;
}
