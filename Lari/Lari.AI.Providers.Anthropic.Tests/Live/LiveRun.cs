using System.Globalization;
using System.Text.RegularExpressions;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Pricing;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests.Live;

/// <summary>Names of the environment variables of the live suite.</summary>
internal static class LiveVariables
{
    public const string Enable = "LARI_TEST_LIVE_ANTHROPIC";
    public const string ApiKey = "LARI_TEST_LIVE_ANTHROPIC_API_KEY";
    public const string Model = "LARI_TEST_LIVE_ANTHROPIC_MODEL";
    public const string ModelB = "LARI_TEST_LIVE_ANTHROPIC_MODEL_B";
    public const string MaxCost = "LARI_TEST_LIVE_ANTHROPIC_MAX_COST_USD";
    public const string MaxSeconds = "LARI_TEST_LIVE_ANTHROPIC_MAX_SECONDS";
    public const string BaseUrl = "LARI_TEST_LIVE_ANTHROPIC_BASE_URL";
    public const string Steps = "LARI_TEST_LIVE_ANTHROPIC_STEPS";
    public const string WorkspaceId = "LARI_TEST_LIVE_ANTHROPIC_WORKSPACE_ID";
    public const string MaxRetries = "LARI_TEST_LIVE_ANTHROPIC_MAX_RETRIES";
    public const string DryRun = "LARI_TEST_LIVE_ANTHROPIC_DRYRUN";

    /// <summary>The suite's own default cost cap per run; the shared library default (0.05) is too small for the cache and thinking steps.</summary>
    public const decimal DefaultMaxCostUsd = 0.25m;
}

/// <summary>The steps of the suite. The base steps always run; the extras are opt-in through the steps variable.</summary>
internal static class LiveSteps
{
    public const string Models = "models";
    public const string Completion = "completion";
    public const string Streaming = "streaming";
    public const string Tools = "tools";
    public const string Cache = "cache";
    public const string Cache1h = "cache1h";
    public const string Thinking = "thinking";
    public const string Errors = "errors";
    public const string ModelB = "modelb";

    public static readonly string[] Base = [Models, Completion, Streaming, Tools];
    public static readonly string[] Extras = [Cache, Cache1h, Thinking, Errors, ModelB];

    /// <summary>Free steps: no billable tokens. <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [Models, Errors];

    public static IReadOnlySet<string> All { get; } = new HashSet<string>([.. Base, .. Extras], StringComparer.Ordinal);

    /// <summary>
    /// Parses the steps variable: empty means the base steps; <c>all</c> adds every extra; <c>readonly</c> selects only
    /// the free steps; otherwise the base steps plus the listed extras. A typo fails loudly instead of silently skipping.
    /// </summary>
    public static IReadOnlySet<string> Parse(string? value)
    {
        var selected = new HashSet<string>(Base, StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value)) return selected;
        var names = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.ToLowerInvariant()).ToList();
        if (names.Contains("readonly")) return new HashSet<string>(Free, StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (name == "all") { foreach (var extra in Extras) selected.Add(extra); }
            else if (Extras.Contains(name) || Base.Contains(name)) selected.Add(name);
            else throw new InvalidOperationException(
                $"{LiveVariables.Steps} names the unknown step '{name}'. Valid: {string.Join(", ", Extras)}, all, readonly.");
        }

        return selected;
    }
}

/// <summary>Thrown when the next call could take the run over its cost cap; the scenario stops and is reported as skipped.</summary>
internal sealed class LiveStopException(string message) : Exception(message);

/// <summary>A scenario failure whose text has already been redacted. The original exception is not chained, so a key cannot leak through it.</summary>
public sealed class LiveScenarioException(string message) : Exception(message);

/// <summary>
/// Cost guard of the run. Before every call it adds the worst-case cost of that call (estimated input plus the full
/// output ceiling, at the highest input-side rate of the model) to the spend so far and refuses the call when the total
/// would pass the cap. After the call it adds the real cost, computed from the usage with the pricing seed of the
/// adapter and the cost calculator of the runtime, the same pair that fills the usage ledger. A model without a price is
/// charged at the most expensive seeded model, so the guard never under-counts.
/// </summary>
internal sealed class LiveCostGuard(decimal capUsd)
{
    private readonly AnthropicPricingProvider _pricing = new(new ConfigurationBuilder().Build());
    private readonly DefaultCostCalculator _calculator = new();
    private readonly object _gate = new();
    private decimal _spent;

    public decimal Cap { get; } = capUsd;

    public decimal Spent { get { lock (_gate) return _spent; } }

    public async Task<ModelPricing> PricingAsync(string model)
    {
        if (await _pricing.GetPricingAsync(model) is { } known) return known;
        var all = await _pricing.GetAllPricingAsync();
        return all.OrderByDescending(p => p.PricePer1MOutput).First();
    }

    public async Task<bool> IsPricedAsync(string model) => await _pricing.GetPricingAsync(model) is not null;

    public async Task<decimal> WorstCaseAsync(string model, int estimatedInputTokens, int maxOutputTokens)
    {
        var p = await PricingAsync(model);
        var inputRate = new[] { p.PricePer1MInput, p.PricePer1MCacheWrite ?? 0m, p.PricePer1MCacheWrite1h ?? 0m }.Max();
        return estimatedInputTokens / 1_000_000m * inputRate + maxOutputTokens / 1_000_000m * p.PricePer1MOutput;
    }

    /// <summary>Stops the scenario when the call could pass the cap.</summary>
    public void Authorize(string what, decimal worstCaseUsd)
    {
        lock (_gate)
        {
            if (_spent + worstCaseUsd > Cap)
                throw new LiveStopException(
                    $"Stopped before {what}: spent {_spent.ToString("F6", CultureInfo.InvariantCulture)} USD plus a worst case of "
                    + $"{worstCaseUsd.ToString("F6", CultureInfo.InvariantCulture)} USD would pass the cap of "
                    + $"{Cap.ToString(CultureInfo.InvariantCulture)} USD. Raise {LiveVariables.MaxCost} to continue.");
        }
    }

    /// <summary>The cost of one call from its usage, without adding it to the spend.</summary>
    public async Task<decimal> CostOfAsync(string model, UsageDetails usage)
    {
        var counts = usage.AdditionalCounts;
        var write = (int)(counts?.GetValueOrDefault("cache_write_input_tokens") ?? 0);
        var write1h = (int)(counts?.GetValueOrDefault("cache_write_1h_input_tokens") ?? 0);
        return _calculator.Calculate(
            new TokenUsage(
                (int)(usage.InputTokenCount ?? 0),
                (int)(usage.OutputTokenCount ?? 0),
                (int)(usage.CachedInputTokenCount ?? 0),
                write,
                (int?)usage.ReasoningTokenCount,
                write1h),
            await PricingAsync(model));
    }

    /// <summary>Adds the real cost of a finished call. Without usage the worst case is charged.</summary>
    public async Task<decimal> RecordAsync(string model, UsageDetails? usage, decimal worstCaseUsd)
    {
        var cost = usage is null ? worstCaseUsd : await CostOfAsync(model, usage);
        lock (_gate) _spent += cost;
        return cost;
    }
}

/// <summary>Redacts API keys from anything the suite prints or throws.</summary>
internal static partial class LiveRedactor
{
    public const string Mask = "[redacted]";

    public static string Apply(string? text, string? knownKey)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var result = text;
        if (!string.IsNullOrEmpty(knownKey) && knownKey.Length >= 6) result = result.Replace(knownKey, Mask, StringComparison.Ordinal);
        return KeyPattern().Replace(result, Mask);
    }

    // Anthropic keys start with sk-ant-; also catch any bearer-looking long token after a key header name.
    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_\-]{3,}|(?<=x-api-key[""':= ]{1,4})[A-Za-z0-9_\-]{12,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}

/// <summary>Counts requests and keeps the request ids, so a scenario can prove "no request was sent" and report ids.</summary>
internal sealed class CountingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private int _count;
    private readonly List<string> _requestIds = [];

    public int Count => Volatile.Read(ref _count);

    public IReadOnlyList<string> RequestIds { get { lock (_requestIds) return [.. _requestIds]; } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _count);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Headers.TryGetValues("request-id", out var ids) && ids.FirstOrDefault() is { } id)
            lock (_requestIds) _requestIds.Add(id);
        return response;
    }
}

/// <summary>An adapter client with its request counter.</summary>
internal sealed class LiveClient(AnthropicChatClient client, CountingHandler counter, HttpClient http, string model) : IDisposable
{
    public AnthropicChatClient Client { get; } = client;

    public CountingHandler Counter { get; } = counter;

    public string Model { get; } = model;

    public void Dispose()
    {
        Client.Dispose();
        http.Dispose();
    }
}

/// <summary>
/// The configuration and shared state of one run of the live suite: settings from the environment, the selected steps,
/// the cost guard and (in dry-run mode) the fake upstream. In dry-run mode nothing leaves the process: every client is
/// built over the fake handler, there is no code path to a real network.
/// </summary>
internal sealed class LiveRun
{
    public const string DefaultModel = "claude-haiku-5-5";
    public const string DefaultModelB = "claude-sonnet-5-5";
    public const string BadKey = "sk-ant-invalid-test";

    private static readonly Lazy<LiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private LiveRun(
        LiveContractSettings settings, bool dryRun, string? model, string? modelB, IReadOnlySet<string> steps,
        string baseUrl, string? workspaceId, int maxRetries, FakeAnthropicUpstream? upstream)
    {
        Settings = settings;
        DryRun = dryRun;
        Model = model;
        ModelB = modelB;
        Steps = steps;
        BaseUrl = baseUrl;
        WorkspaceId = workspaceId;
        MaxRetries = maxRetries;
        Upstream = upstream;
        Cost = new LiveCostGuard(settings.MaxCostUsd);
    }

    /// <summary>The run configured from the process environment, created once so the cost guard spans every scenario.</summary>
    public static LiveRun Shared => SharedRun.Value;

    public LiveContractSettings Settings { get; }

    public bool DryRun { get; }

    public string? Model { get; }

    public string? ModelB { get; }

    public IReadOnlySet<string> Steps { get; }

    public string BaseUrl { get; }

    public string? WorkspaceId { get; }

    public int MaxRetries { get; }

    public FakeAnthropicUpstream? Upstream { get; }

    /// <summary>True for a real run: a cost stop skips the test. Offline tests of the guard set it to false to observe the stop itself.</summary>
    public bool SkipOnStop { get; set; } = true;

    public LiveCostGuard Cost { get; }

    /// <summary>Facts handed from one step to a later one (for example the usage of the plain completion).</summary>
    public Dictionary<string, long> Facts { get; } = new();

    public string ApiKey => DryRun ? FakeAnthropicUpstream.ValidKey : Settings.ApiKey;

    /// <summary>A dry run over the fake upstream, with every step selected, for tests.</summary>
    public static LiveRun CreateDryRun(IReadOnlySet<string>? steps = null, decimal? capUsd = null)
        => Create(name => name switch
        {
            LiveVariables.DryRun => "1",
            LiveVariables.Steps => steps is null ? null : string.Join(",", steps),
            LiveVariables.MaxCost => capUsd?.ToString(CultureInfo.InvariantCulture),
            _ => null
        });

    /// <summary>Builds the run from a variable source. Validates only when the suite is enabled, so stray variables never break normal runs.</summary>
    public static LiveRun Create(Func<string, string?> env)
    {
        var dry = env(LiveVariables.DryRun) == "1";
        string? Lookup(string name)
        {
            if (dry && name == LiveVariables.Enable) return "1";
            if (dry && name == LiveVariables.ApiKey) return FakeAnthropicUpstream.ValidKey;
            if (name == LiveVariables.MaxCost && string.IsNullOrWhiteSpace(env(name)))
                return LiveVariables.DefaultMaxCostUsd.ToString(CultureInfo.InvariantCulture);
            return env(name);
        }

        var settings = LiveContractSettings.Load("anthropic", Lookup);
        var model = Clean(env(LiveVariables.Model)) ?? (dry ? DefaultModel : null);
        var modelB = Clean(env(LiveVariables.ModelB)) ?? (dry ? DefaultModelB : null);
        var baseUrl = Clean(env(LiveVariables.BaseUrl)) ?? AnthropicOptions.DefaultBaseUrl;
        IReadOnlySet<string> steps;
        if (!settings.Enabled) steps = LiveSteps.Parse(null);
        else if (dry && string.IsNullOrWhiteSpace(env(LiveVariables.Steps))) steps = LiveSteps.All;
        else steps = LiveSteps.Parse(env(LiveVariables.Steps));
        var maxRetries = int.TryParse(env(LiveVariables.MaxRetries), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 0, 5)
            : 0;
        if (settings.Enabled && !dry
            && !(Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"{LiveVariables.BaseUrl} must be an https URL; the live suite refuses anything else.");
        }

        return new LiveRun(
            settings, dry, model, modelB, steps,
            dry ? AnthropicOptions.DefaultBaseUrl : baseUrl,
            Clean(env(LiveVariables.WorkspaceId)), maxRetries,
            dry ? new FakeAnthropicUpstream() : null);
    }

    /// <summary>Starts a scenario of <paramref name="step"/>: skips the test unless the run is enabled, the step selected and the cost cap high enough.</summary>
    public static LiveRun Begin(string step, decimal estimatedCostUsd)
    {
        var run = Shared;
        var gate = run.Gate(step, estimatedCostUsd);
        Assert.SkipUnless(gate.CanRun, gate.SkipReason);
        return run;
    }

    public LiveContractGate Gate(string step, decimal estimatedCostUsd)
    {
        var gate = Settings.Evaluate(estimatedCostUsd);
        if (!gate.CanRun) return gate;
        if (Model is null)
            return new(false, $"Set {LiveVariables.Model} to the model id to test (for example {DefaultModel}).");
        if (!Steps.Contains(step))
            return new(false, $"Step '{step}' is not selected; add it to {LiveVariables.Steps}.");
        if (step == LiveSteps.ModelB && ModelB is null)
            return new(false, $"Set {LiveVariables.ModelB} to a second model id (for example {DefaultModelB}).");
        return gate;
    }

    /// <summary>Builds an adapter client over the real network (live) or over the fake upstream (dry run).</summary>
    public LiveClient CreateClient(string model, string? apiKey = null, Action<AnthropicOptions>? configure = null)
    {
        var options = new AnthropicOptions
        {
            ApiKey = apiKey ?? ApiKey,
            Model = model,
            BaseUrl = BaseUrl,
            WorkspaceId = WorkspaceId,
            MaxRetries = MaxRetries
        };
        configure?.Invoke(options);
        HttpMessageHandler inner = Upstream is { } fake
            ? fake.Handler
            : new SocketsHttpHandler { AllowAutoRedirect = false };
        var counter = new CountingHandler(inner);
        var http = new HttpClient(counter) { Timeout = TimeSpan.FromMinutes(5) };
        return new LiveClient(new AnthropicChatClient(options, http), counter, http, model);
    }

    public string Redact(string? text) => LiveRedactor.Apply(LiveRedactor.Apply(text, DryRun ? null : SafeKey()), BadKey);

    private string? SafeKey() { try { return Settings.ApiKey; } catch (InvalidOperationException) { return null; } }

    public void Write(string line)
    {
        var text = (DryRun ? "[live-anthropic][dry-run] " : "[live-anthropic] ") + Redact(line);
        Console.WriteLine(text);
        TestContext.Current.TestOutputHelper?.WriteLine(text);
    }

    /// <summary>Runs one scenario: time limit, redaction of every failure, cost stop reporting and a result line.</summary>
    public async Task RunAsync(string name, Func<LiveScenario, Task> body, double timeFactor = 1)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(Settings.MaxDuration.TotalSeconds * timeFactor));
        var scenario = new LiveScenario(this, limit.Token);
        try
        {
            await body(scenario);
            Write($"{name}: PASSED{(DryRun ? " (dry run)" : string.Empty)} | {string.Join("; ", scenario.Notes)} | "
                  + $"spent {Cost.Spent.ToString("F6", CultureInfo.InvariantCulture)} of {Cost.Cap.ToString(CultureInfo.InvariantCulture)} USD");
        }
        catch (LiveStopException stop)
        {
            Write($"{name}: STOPPED | {stop.Message}");
            if (!SkipOnStop) throw;
            Assert.Skip(Redact(stop.Message));
        }
        catch (Exception ex)
        {
            var timedOut = limit.IsCancellationRequested;
            var text = Redact($"{ex.GetType().Name}: {ex.Message}{(timedOut ? " (the time limit of " + (Settings.MaxDuration.TotalSeconds * timeFactor).ToString(CultureInfo.InvariantCulture) + " s was reached)" : string.Empty)}\n{ex.StackTrace}");
            Write($"{name}: FAILED | {text.Split('\n')[0]}");
            throw new LiveScenarioException($"{name} failed: {text}");
        }
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>The handle a scenario body gets: its cancellation token, notes for the result line and cost-guarded calls.</summary>
internal sealed class LiveScenario(LiveRun run, CancellationToken token)
{
    public LiveRun Run { get; } = run;

    public CancellationToken Token { get; } = token;

    public List<string> Notes { get; } = [];

    public void Note(string text) => Notes.Add(text);

    /// <summary>The options the suite pins: 1,024 output tokens or more and low effort.</summary>
    public static ChatOptions Options(int maxOutputTokens = 1024, ReasoningOutput? output = null)
        => new()
        {
            MaxOutputTokens = maxOutputTokens,
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low, Output = output }
        };

    public async Task<ChatResponse> CompleteAsync(LiveClient client, IReadOnlyList<ChatMessage> messages, ChatOptions options)
    {
        var worst = await Authorize(client, messages, options);
        ChatResponse? response = null;
        try
        {
            response = await client.Client.GetResponseAsync(messages, options, Token);
            return response;
        }
        finally
        {
            if (response is not null) await Run.Cost.RecordAsync(client.Model, response.Usage, worst);
        }
    }

    public async Task<List<ChatResponseUpdate>> StreamAsync(LiveClient client, IReadOnlyList<ChatMessage> messages, ChatOptions options)
    {
        var worst = await Authorize(client, messages, options);
        var updates = new List<ChatResponseUpdate>();
        try
        {
            await foreach (var update in client.Client.GetStreamingResponseAsync(messages, options, Token))
                updates.Add(update);
            return updates;
        }
        finally
        {
            // A failed stream is charged only for the usage it reported (the adapter emits a partial usage on error).
            var usage = updates.SelectMany(u => u.Contents.OfType<UsageContent>()).LastOrDefault()?.Details;
            if (usage is not null) await Run.Cost.RecordAsync(client.Model, usage, worst);
        }
    }

    private async Task<decimal> Authorize(LiveClient client, IReadOnlyList<ChatMessage> messages, ChatOptions options)
    {
        var chars = messages.Sum(m => m.Contents.Sum(c => c switch
        {
            TextContent t => t.Text.Length,
            TextReasoningContent r => r.Text.Length + (r.ProtectedData?.Length ?? 0),
            _ => 100
        }));
        var toolOverhead = options.Tools?.Count > 0 ? 600 : 0;
        var estimatedInput = chars / 3 + 64 + toolOverhead;
        var worst = await Run.Cost.WorstCaseAsync(client.Model, estimatedInput, options.MaxOutputTokens ?? 4096);
        Run.Cost.Authorize($"a call to {client.Model}", worst);
        return worst;
    }
}
