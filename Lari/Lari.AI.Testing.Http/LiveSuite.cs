using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Testing.Http;

/// <summary>Thrown when the next scenario would take the run over its cost cap; the test is reported as skipped.</summary>
public sealed class LiveStopException(string message) : Exception(message);

/// <summary>A scenario failure whose text has already been redacted. The original exception is not chained, so a key cannot leak through it.</summary>
public sealed class LiveScenarioException(string message) : Exception(message);

/// <summary>The facts a scenario body hands back: its cancellation token and the notes printed on the result line.</summary>
public sealed class LiveScenario(LiveSuite suite, CancellationToken token)
{
    /// <summary>The suite the scenario runs in.</summary>
    public LiveSuite Suite { get; } = suite;

    /// <summary>Cancels when the time limit of the scenario is reached.</summary>
    public CancellationToken Token { get; } = token;

    /// <summary>Facts to record in the run record (never secrets; they are redacted anyway).</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Adds a fact to the result line.</summary>
    public void Note(string text) => Notes.Add(text);
}

/// <summary>
/// Shared harness of the opt-in live suites of the providers that follow the Anthropic suite.
/// It has no test-framework dependency: the suites call <see cref="Gate"/> and turn the result into a skip.
/// Everything comes from environment variables named after the provider, read through an injected function so harness
/// tests never touch the process environment. It provides the gate (switch, key, required variables, step, cost cap),
/// a run-level cost guard that adds the declared estimate of each scenario to the spend so far and stops before a
/// scenario that could pass the cap, a time limit per scenario, redaction of secrets from everything printed or thrown,
/// and the dry run: with <c>LARI_TEST_LIVE_&lt;PROVIDER&gt;_DRYRUN=1</c> the suite runs against a local fake with a fake
/// key, every handler built by <see cref="CreateHandler"/> refuses any host that does not end in <c>.invalid</c>, and
/// there is no code path to a real network.
/// </summary>
public sealed partial class LiveSuite
{
    /// <summary>The fake key of the dry run. Deliberately not shaped like any provider key.</summary>
    public const string FakeKey = "dry-run-fake-key-not-a-secret";

    /// <summary>The only host suffix a dry run may reach.</summary>
    public const string FakeHostSuffix = ".invalid";

    private readonly Func<string, string?> _env;
    private readonly IReadOnlyDictionary<string, string> _dryDefaults;
    private readonly IReadOnlyList<string> _secretSuffixes;
    private readonly object _gate = new();
    private readonly List<LiveRequestCounter> _counters = [];
    private decimal _spent;

    private LiveSuite(
        string provider, Func<string, string?> env, bool dryRun, bool usesApiKey, decimal maxCostUsd, TimeSpan maxDuration,
        IReadOnlyList<string> steps, IReadOnlyList<string> freeSteps, IReadOnlyDictionary<string, string> dryDefaults,
        IReadOnlyList<string> secretSuffixes)
    {
        Provider = provider;
        _env = env;
        DryRun = dryRun;
        UsesApiKey = usesApiKey;
        MaxCostUsd = maxCostUsd;
        MaxDuration = maxDuration;
        Steps = steps;
        FreeSteps = freeSteps;
        _dryDefaults = dryDefaults;
        _secretSuffixes = secretSuffixes;
        var enabled = dryRun || env(EnableVariable(provider)) == "1";
        Enabled = enabled;
        SelectedSteps = enabled ? ParseSteps(env(StepsVariable(provider)), steps, freeSteps, provider) : new HashSet<string>(steps);
    }

    /// <summary>The provider key, upper-cased with non-alphanumerics replaced by <c>_</c>.</summary>
    public string Provider { get; }

    /// <summary>True for the dry run (local fake, fake key, no network).</summary>
    public bool DryRun { get; }

    /// <summary>True when the live switch is exactly <c>1</c>, or in the dry run.</summary>
    public bool Enabled { get; }

    /// <summary>True when the provider uses a single API key (false for the cloud-credential providers).</summary>
    public bool UsesApiKey { get; }

    /// <summary>The run-level cost cap in US dollars.</summary>
    public decimal MaxCostUsd { get; }

    /// <summary>The wall-clock cap of one scenario.</summary>
    public TimeSpan MaxDuration { get; }

    /// <summary>Every step name the suite knows.</summary>
    public IReadOnlyList<string> Steps { get; }

    /// <summary>The steps that cost nothing; <c>readonly</c> selects only these.</summary>
    public IReadOnlyList<string> FreeSteps { get; }

    /// <summary>The steps selected by the steps variable (all when it is empty).</summary>
    public IReadOnlySet<string> SelectedSteps { get; }

    /// <summary>Estimated spend of the scenarios run so far.</summary>
    public decimal Spent { get { lock (_gate) return _spent; } }

    /// <summary>Optional extra sink for result lines, set by the test framework wrapper.</summary>
    public Action<string>? Sink { get; set; }

    /// <summary>Requests sent through handlers built by <see cref="CreateHandler"/>, all handlers together.</summary>
    public int RequestCount { get { lock (_counters) return _counters.Sum(c => c.Count); } }

    /// <summary>The name of the switch variable.</summary>
    public static string EnableVariable(string provider) => $"LARI_TEST_LIVE_{Normalize(provider)}";

    /// <summary>The name of the dry run variable.</summary>
    public static string DryRunVariable(string provider) => $"LARI_TEST_LIVE_{Normalize(provider)}_DRYRUN";

    /// <summary>The name of the step selection variable.</summary>
    public static string StepsVariable(string provider) => $"LARI_TEST_LIVE_{Normalize(provider)}_STEPS";

    /// <summary>The name of a provider variable, for example <c>MODEL</c>.</summary>
    public static string VariableName(string provider, string suffix) => $"LARI_TEST_LIVE_{Normalize(provider)}_{suffix}";

    /// <summary>
    /// Builds the suite from a variable source. Validates the steps only when the suite is enabled, so stray variables
    /// never break a normal run. <paramref name="dryDefaults"/> supplies the values of the required variables in the dry run.
    /// </summary>
    public static LiveSuite Create(
        string provider,
        Func<string, string?> env,
        IReadOnlyList<string> steps,
        IReadOnlyList<string> freeSteps,
        bool usesApiKey = true,
        IReadOnlyDictionary<string, string>? dryDefaults = null,
        IReadOnlyList<string>? secretSuffixes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(env);
        var dry = env(DryRunVariable(provider)) == "1";
        var settings = LiveContractSettings.Load(provider, env);
        return new LiveSuite(
            Normalize(provider), env, dry, usesApiKey, settings.MaxCostUsd, settings.MaxDuration, steps, freeSteps,
            dryDefaults ?? new Dictionary<string, string>(), secretSuffixes ?? ["API_KEY"]);
    }

    /// <summary>The API key: the fake key in the dry run, the environment value otherwise. Never print it.</summary>
    public string ApiKey => DryRun
        ? FakeKey
        : Clean(_env(VariableName(Provider, "API_KEY"))) ?? throw new InvalidOperationException($"{VariableName(Provider, "API_KEY")} is not set.");

    /// <summary>
    /// The value of <c>LARI_TEST_LIVE_&lt;PROVIDER&gt;_&lt;suffix&gt;</c>, or in the dry run the default supplied by the suite,
    /// or null. Whitespace-only values count as unset.
    /// </summary>
    public string? Variable(string suffix)
    {
        var value = Clean(_env(VariableName(Provider, suffix)));
        if (value is not null) return value;
        return DryRun && _dryDefaults.TryGetValue(suffix, out var fallback) ? fallback : null;
    }

    /// <summary>
    /// Decides whether a scenario of <paramref name="step"/> whose worst-case cost is <paramref name="estimatedCostUsd"/>
    /// may run. Fails closed: not enabled, no key, a missing required variable, a step that is not selected or an
    /// estimate above the cap means skip. The reason never contains a secret.
    /// </summary>
    public LiveContractGate Gate(string step, decimal estimatedCostUsd, params string[] requiredVariableSuffixes)
    {
        if (!Enabled)
        {
            return new(false, $"Live contract test is opt-in: set {EnableVariable(Provider)}=1 "
                + $"(or {DryRunVariable(Provider)}=1 for the local dry run).");
        }

        if (UsesApiKey && !DryRun && Clean(_env(VariableName(Provider, "API_KEY"))) is null)
        {
            return new(false, $"Set {VariableName(Provider, "API_KEY")} to the provider API key.");
        }

        foreach (var suffix in requiredVariableSuffixes)
        {
            if (Variable(suffix) is null)
            {
                return new(false, $"Set {VariableName(Provider, suffix)} (required by this scenario).");
            }
        }

        if (!SelectedSteps.Contains(step))
        {
            return new(false, $"Step '{step}' is not selected; add it to {StepsVariable(Provider)}.");
        }

        if (estimatedCostUsd > MaxCostUsd)
        {
            return new(false,
                $"The scenario can cost up to {estimatedCostUsd.ToString(CultureInfo.InvariantCulture)} USD, above the cap of "
                + $"{MaxCostUsd.ToString(CultureInfo.InvariantCulture)} USD; raise {LiveContractSettings.MaxCostVariable(Provider)} to run it.");
        }

        return new(true, string.Empty);
    }

    /// <summary>
    /// Adds the declared estimate of a scenario to the spend so far, or throws <see cref="LiveStopException"/> when the total
    /// would pass the cap. Called by <see cref="RunAsync"/> before the body runs, so a stopped scenario makes no request.
    /// </summary>
    public void Reserve(string what, decimal estimatedCostUsd)
    {
        lock (_gate)
        {
            if (_spent + estimatedCostUsd > MaxCostUsd)
            {
                throw new LiveStopException(
                    $"Stopped before {what}: estimated spend {_spent.ToString("F4", CultureInfo.InvariantCulture)} USD plus "
                    + $"{estimatedCostUsd.ToString("F4", CultureInfo.InvariantCulture)} USD would pass the cap of "
                    + $"{MaxCostUsd.ToString(CultureInfo.InvariantCulture)} USD. Raise {LiveContractSettings.MaxCostVariable(Provider)} to continue.");
            }

            _spent += estimatedCostUsd;
        }
    }

    /// <summary>
    /// The base URL a client must use: in the dry run a <c>.invalid</c> host that only the fake handler answers; live the
    /// optional override variable or <paramref name="liveDefault"/>, which must be https.
    /// </summary>
    public string BaseUrl(string liveDefault, string dryUrl)
    {
        if (DryRun) return dryUrl;
        var url = Variable("BASE_URL") ?? liveDefault;
        if (!(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"{VariableName(Provider, "BASE_URL")} must be an https URL; the live suite refuses anything else.");
        }

        return url;
    }

    /// <summary>
    /// Builds the handler of a client. Dry run: wraps <paramref name="fake"/> and refuses any request whose host does not
    /// end in <c>.invalid</c>. Live: a real handler that never follows a redirect. Both count requests.
    /// </summary>
    public HttpMessageHandler CreateHandler(Func<HttpMessageHandler> fake)
    {
        ArgumentNullException.ThrowIfNull(fake);
        var counter = new LiveRequestCounter();
        lock (_counters) _counters.Add(counter);
        HttpMessageHandler inner = DryRun
            ? new DryRunHostGuard(fake())
            : new SocketsHttpHandler { AllowAutoRedirect = false };
        return new CountingHandler(inner, counter);
    }

    /// <summary>Runs one scenario: cost reservation, time limit, redaction of every failure and a result line.</summary>
    public async Task RunAsync(string name, decimal estimatedCostUsd, Func<LiveScenario, Task> body, double timeFactor = 1)
    {
        try
        {
            Reserve(name, estimatedCostUsd);
        }
        catch (LiveStopException stop)
        {
            Write($"{name}: STOPPED | {stop.Message}");
            throw;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(MaxDuration.TotalSeconds * timeFactor));
        var scenario = new LiveScenario(this, limit.Token);
        try
        {
            await body(scenario).ConfigureAwait(false);
            Write($"{name}: PASSED{(DryRun ? " (dry run)" : string.Empty)} | {string.Join("; ", scenario.Notes)} | "
                  + $"estimated spend {Spent.ToString("F4", CultureInfo.InvariantCulture)} of {MaxCostUsd.ToString(CultureInfo.InvariantCulture)} USD");
        }
        catch (Exception ex)
        {
            var timedOut = limit.IsCancellationRequested;
            var text = Redact($"{ex.GetType().Name}: {ex.Message}"
                + (timedOut ? $" (the time limit of {(MaxDuration.TotalSeconds * timeFactor).ToString(CultureInfo.InvariantCulture)} s was reached)" : string.Empty)
                + (scenario.Notes.Count > 0 ? $" | notes so far: {string.Join("; ", scenario.Notes)}" : string.Empty));
            Write($"{name}: FAILED | {text}");
            throw new LiveScenarioException($"{name} failed: {text}");
        }
    }

    /// <summary>Prints one line, redacted, to the console and the optional sink.</summary>
    public void Write(string line)
    {
        var text = $"[live-{Provider.ToLowerInvariant()}]{(DryRun ? "[dry-run]" : string.Empty)} {Redact(line)}";
        Console.WriteLine(text);
        Sink?.Invoke(text);
    }

    /// <summary>
    /// Removes secrets from text: the values of the secret variables (key, project and account identifiers) and anything that
    /// looks like a bearer token, a provider key, a cloud access key id, a cloud account id, an ARN or a private key.
    /// </summary>
    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var result = text;
        foreach (var suffix in _secretSuffixes)
        {
            var secret = Variable(suffix);
            if (secret is { Length: >= 4 }) result = result.Replace(secret, Mask, StringComparison.Ordinal);
        }

        result = result.Replace(FakeKey, Mask, StringComparison.Ordinal);
        return SecretPattern().Replace(result, Mask);
    }

    /// <summary>The replacement of a redacted secret.</summary>
    public const string Mask = "[redacted]";

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Normalize(string provider)
        => new(provider.Trim().ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

    private static IReadOnlySet<string> ParseSteps(string? value, IReadOnlyList<string> steps, IReadOnlyList<string> freeSteps, string provider)
    {
        if (string.IsNullOrWhiteSpace(value)) return new HashSet<string>(steps, StringComparer.Ordinal);
        var names = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.ToLowerInvariant()).ToList();
        if (names.Contains("readonly")) return new HashSet<string>(freeSteps, StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (name == "all") { foreach (var step in steps) selected.Add(step); }
            else if (steps.Contains(name)) selected.Add(name);
            else throw new InvalidOperationException(
                $"{StepsVariable(provider)} names the unknown step '{name}'. Valid: {string.Join(", ", steps)}, all, readonly.");
        }

        return selected;
    }

    [GeneratedRegex(
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|$)"
        + @"|Bearer\s+[A-Za-z0-9._~+/=\-]{8,}"
        + @"|\bsk-[A-Za-z0-9_\-]{8,}"
        + @"|\bya29\.[A-Za-z0-9_\-]{8,}"
        + @"|\b(?:AKIA|ASIA|AIza)[A-Za-z0-9_\-]{12,}"
        + @"|arn:aws[A-Za-z\-]*:[^\s""',;]+"
        + @"|\b\d{12}\b"
        + @"|(?<=(?:api[_\-]?key|x-api-key|x-goog-api-key|token|secret)[""':= ]{1,4})[A-Za-z0-9_\-]{12,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();
}

internal sealed class LiveRequestCounter
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Increment() => Interlocked.Increment(ref _count);
}

internal sealed class CountingHandler(HttpMessageHandler inner, LiveRequestCounter counter) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        counter.Increment();
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>Fails closed in the dry run: a request to any host that does not end in <c>.invalid</c> is refused before it can leave the process.</summary>
internal sealed class DryRunHostGuard(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var host = request.RequestUri?.Host ?? string.Empty;
        if (!host.EndsWith(LiveSuite.FakeHostSuffix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Dry run refused a request to '{host}': only hosts ending in '{LiveSuite.FakeHostSuffix}' are allowed.");
        }

        return base.SendAsync(request, cancellationToken);
    }
}
