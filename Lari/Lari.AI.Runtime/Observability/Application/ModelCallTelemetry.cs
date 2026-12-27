using System.Collections.Concurrent;
using System.Diagnostics;
using Lari.AI.Core.Observability.Domain;
using Lari.AI.Core.Observability.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Observability.Application;

/// <summary>
/// Settings of the model-call telemetry (<c>Lari:Observability:*</c>). Content capture is off by default: spans and metrics carry
/// provider, model, token counts, cost and timing, never a prompt or a response.
/// </summary>
public sealed class ModelCallTelemetryOptions
{
    /// <summary>Default for <see cref="ModelCallTelemetryOptions.MaxContentLength"/>, in characters.</summary>
    public const int DefaultMaxContentLength = 2000;
    /// <summary>Default for <see cref="ModelCallTelemetryOptions.MaxLabelValues"/>.</summary>
    public const int DefaultMaxLabelValues = 50;

    /// <summary>
    /// <c>Lari:Observability:CaptureContent</c>. When true, the model-call span gets the prompt and the response as truncated,
    /// redacted span events. Requires a registered <see cref="IModelCallContentScrubber"/>; without one nothing is captured.
    /// </summary>
    public bool CaptureContent { get; init; }

    /// <summary>Characters kept per captured prompt (its end: the newest turn) or response (its start) (<c>Lari:Observability:ModelCalls:MaxContentLength</c>).</summary>
    public int MaxContentLength { get; init; } = DefaultMaxContentLength;

    /// <summary>
    /// Distinct provider values and distinct model values each metric family accepts before further values are folded into
    /// <c>other</c> (<c>Lari:Observability:ModelCalls:MaxLabelValues</c>).
    /// </summary>
    public int MaxLabelValues { get; init; } = DefaultMaxLabelValues;

    /// <summary>Optional salt of the tenant hash on spans and logs (<c>Lari:Observability:TenantHashSalt</c>).</summary>
    public string? TenantHashSalt { get; init; }

    /// <summary>
    /// Key of the <c>user_hash</c> log field (<c>Lari:Observability:UserHashKey</c>, at least 32 characters). A separate secret from any
    /// export key. Without it log lines carry no <c>user_hash</c>.
    /// </summary>
    public string? UserHashKey { get; init; }

    /// <summary>
    /// Reads the <c>Lari:Observability</c> section and validates it; the defaults when the configuration is <c>null</c>. Throws <see cref="InvalidOperationException"/> for a value outside its range.
    /// </summary>
    public static ModelCallTelemetryOptions FromConfiguration(IConfiguration? configuration)
    {
        if (configuration is null)
        {
            return new ModelCallTelemetryOptions();
        }

        var section = configuration.GetSection("Lari:Observability");
        var options = new ModelCallTelemetryOptions
        {
            CaptureContent = section.GetValue("CaptureContent", false),
            MaxContentLength = section.GetValue("ModelCalls:MaxContentLength", DefaultMaxContentLength),
            MaxLabelValues = section.GetValue("ModelCalls:MaxLabelValues", DefaultMaxLabelValues),
            TenantHashSalt = section["TenantHashSalt"],
            UserHashKey = section["UserHashKey"],
        };
        options.Validate();
        return options;
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> when <see cref="UserHashKey"/> is set but shorter than <see cref="UserHash.MinimumKeyLength"/>, or another value is outside its range.
    /// </summary>
    public void Validate()
    {
        if (!string.IsNullOrWhiteSpace(UserHashKey) && UserHashKey.Length < UserHash.MinimumKeyLength)
        {
            throw new InvalidOperationException($"Lari:Observability:UserHashKey must be at least {UserHash.MinimumKeyLength} characters.");
        }

        if (MaxContentLength is < 16 or > 100_000)
        {
            throw new InvalidOperationException("Lari:Observability:ModelCalls:MaxContentLength must be between 16 and 100000.");
        }

        if (MaxLabelValues is < 1 or > 1000)
        {
            throw new InvalidOperationException("Lari:Observability:ModelCalls:MaxLabelValues must be between 1 and 1000.");
        }
    }
}

/// <summary>
/// Normalizes provider and model ids into metric label values and caps how many distinct values exist. A model id comes from
/// configuration or from the provider's response, so an unbounded stream of values (a typo, a per-request model name) would
/// create unbounded Prometheus series; once the cap is reached every new value is recorded as <c>other</c>. Values seen before
/// the cap keep their own series.
/// </summary>
public sealed class ModelMetricLabels
{
    /// <summary>The label value for any value beyond the cap of distinct values.</summary>
    public const string Other = "other";
    /// <summary>The label value for a missing or blank value.</summary>
    public const string Unknown = "unknown";
    private const int MaxLength = 64;

    private readonly int _max;
    private readonly ConcurrentDictionary<string, byte> _providers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _models = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _agents = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the labels; <paramref name="maxDistinctValues"/> is the cap for providers and for models separately, at least 1.
    /// </summary>
    public ModelMetricLabels(int maxDistinctValues = ModelCallTelemetryOptions.DefaultMaxLabelValues)
    {
        _max = Math.Max(1, maxDistinctValues);
    }

    /// <summary>
    /// The metric label of a provider name: normalized, or <c>other</c> once the cap of distinct providers is reached.
    /// </summary>
    public string Provider(string? provider) => Resolve(_providers, Normalize(provider));

    /// <summary>
    /// The metric label of a model name: normalized, or <c>other</c> once the cap of distinct models is reached.
    /// </summary>
    public string Model(string? model) => Resolve(_models, Normalize(model));

    /// <summary>The metric label of an agent name, bounded like <see cref="Model"/>.</summary>
    public string Agent(string? agent) => Resolve(_agents, Normalize(agent));

    /// <summary>Lower case, trimmed, limited to a conservative character set and length; empty becomes <c>unknown</c>.</summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Unknown;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        if (trimmed.Length > MaxLength)
        {
            trimmed = trimmed[..MaxLength];
        }

        return string.Create(trimmed.Length, trimmed, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_' or ':' or '/' ? c : '_';
            }
        });
    }

    private string Resolve(ConcurrentDictionary<string, byte> known, string value)
    {
        if (known.ContainsKey(value))
        {
            return value;
        }

        if (known.Count >= _max)
        {
            return Other;
        }

        // A race can admit a few values past the cap; the bound is approximate by design, never unbounded.
        known.TryAdd(value, 0);
        return value;
    }
}

/// <summary>
/// The one place model-call spans and metrics are produced. The run loop opens a <see cref="ModelCallScope"/> around each model
/// request; every provider goes through that loop, so nothing is instrumented twice and no provider needs its own code. Supporting
/// calls (compaction, query expansion, reranking, entity extraction) and generation calls report tokens and cost through
/// <see cref="RecordSupportingUsage"/> and <see cref="RecordGenerationCost"/>.
/// </summary>
public sealed class ModelCallTelemetry
{
    private readonly ModelCallTelemetryOptions _options;
    private readonly IModelCallContentScrubber? _scrubber;

    /// <summary>
    /// Creates the telemetry; without options content capture is off, and without a scrubber nothing is captured.
    /// </summary>
    public ModelCallTelemetry(ModelCallTelemetryOptions? options = null, IModelCallContentScrubber? scrubber = null)
    {
        _options = options ?? new ModelCallTelemetryOptions();
        _options.Validate();
        _scrubber = scrubber;
        Labels = new ModelMetricLabels(_options.MaxLabelValues);
    }

    /// <summary>The labels that bound the number of metric series.</summary>
    public ModelMetricLabels Labels { get; }

    /// <summary>The options in force.</summary>
    public ModelCallTelemetryOptions Options => _options;

    /// <summary>The tenant hash used on spans and in log lines (<c>TenantHash</c>).</summary>
    public string TenantHash(string? tenantId) => Core.Observability.Domain.TenantHash.Compute(tenantId, _options.TenantHashSalt);

    /// <summary>
    /// Opens the span and the clock of one model request. <paramref name="parent"/> is the run span: the ambient activity is lost
    /// whenever the run loop yields, so the parent is passed explicitly.
    /// </summary>
    public ModelCallScope StartCall(
        Activity? parent,
        string? provider,
        string? requestModel,
        string? agentName,
        string? tenantId,
        bool streaming,
        IEnumerable<ChatMessage>? input = null,
        string? sessionId = null)
    {
        var scope = new ModelCallScope(this, parent, provider, requestModel, agentName, tenantId, streaming, sessionId);
        if (input is not null)
        {
            scope.CaptureInput(input);
        }

        return scope;
    }

    /// <summary>Tokens and cost of a supporting model call (the usage recorder reports these; the run loop reports its own).</summary>
    public void RecordSupportingUsage(string? provider, string? model, UsageDetails? usage, decimal? cost, string? currency, bool unpriced, string purpose = ModelPurpose.Chat)
    {
        var providerLabel = Labels.Provider(provider);
        var modelLabel = Labels.Model(model);
        if (usage is null)
        {
            return;
        }

        RecordTokens(providerLabel, modelLabel, usage.InputTokenCount, usage.OutputTokenCount, usage.CachedInputTokenCount, CacheWriteOf(usage), usage.ReasoningTokenCount, purpose);
        RecordCost(providerLabel, modelLabel, cost, currency, unpriced, purpose);
    }

    /// <summary>Cost of a priced generation call (image, speech, video, avatar). Unpriced calls are counted by <c>lari.generation.usage</c>.</summary>
    public void RecordGenerationCost(string kind, string? provider, string? model, decimal cost, string? currency)
    {
        LariDiagnostics.GenerationCostCounter.Add(
            (double)cost,
            new KeyValuePair<string, object?>("kind", kind),
            new KeyValuePair<string, object?>("provider", Labels.Provider(provider)),
            new KeyValuePair<string, object?>("model", Labels.Model(model)),
            new KeyValuePair<string, object?>("currency", NormalizeCurrency(currency)));
    }

    /// <summary>
    /// The share of the prompt that was read from the provider's cache: cache read / (uncached input + cache read + cache write).
    /// Only defined for Anthropic, whose <c>input_tokens</c> is the uncached part (the Anthropic client stores it unchanged and
    /// adds the cache tokens only to the total). Other providers report a figure that may already include the cached tokens,
    /// so the ratio is not computed for them. Null when the call had no cache tokens or no input.
    /// </summary>
    public static double? CacheHitRatio(string? provider, long? input, long? cacheRead, long? cacheWrite)
    {
        if (!string.Equals(provider, "anthropic", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var total = (input ?? 0) + (cacheRead ?? 0) + (cacheWrite ?? 0);
        return total > 0 && (cacheRead ?? 0) + (cacheWrite ?? 0) > 0 ? (double)(cacheRead ?? 0) / total : null;
    }

    internal static long? CacheWriteOf(UsageDetails usage)
        => usage.AdditionalCounts is { } counts && counts.TryGetValue("cache_write_input_tokens", out var written) ? written : null;

    internal static string NormalizeCurrency(string? currency)
        => string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();

    internal static void RecordTokens(string provider, string model, long? input, long? output, long? cacheRead, long? cacheWrite, long? reasoning, string purpose = ModelPurpose.Chat)
    {
        Add(provider, model, purpose, "input", input);
        Add(provider, model, purpose, "output", output);
        Add(provider, model, purpose, "cache_read", cacheRead);
        Add(provider, model, purpose, "cache_write", cacheWrite);
        Add(provider, model, purpose, "reasoning", reasoning);

        static void Add(string provider, string model, string purpose, string direction, long? count)
        {
            if (count is > 0)
            {
                LariDiagnostics.ModelTokensCounter.Add(
                    count.Value,
                    new KeyValuePair<string, object?>("provider", provider),
                    new KeyValuePair<string, object?>("model", model),
                    new KeyValuePair<string, object?>("direction", direction),
                    new KeyValuePair<string, object?>("purpose", purpose));
            }
        }
    }

    internal static void RecordCost(string provider, string model, decimal? cost, string? currency, bool unpriced, string purpose = ModelPurpose.Chat, string agent = ModelMetricLabels.Unknown)
    {
        if (cost is { } value)
        {
            LariDiagnostics.ModelCostCounter.Add(
                (double)value,
                new KeyValuePair<string, object?>("provider", provider),
                new KeyValuePair<string, object?>("model", model),
                new KeyValuePair<string, object?>("currency", NormalizeCurrency(currency)),
                new KeyValuePair<string, object?>("purpose", purpose),
                new KeyValuePair<string, object?>("agent", agent));
        }
        else if (unpriced)
        {
            LariDiagnostics.ModelUnpricedCallsCounter.Add(
                1,
                new KeyValuePair<string, object?>("provider", provider),
                new KeyValuePair<string, object?>("model", model));
        }
    }

    /// <param name="keepEnd">Keep the end of a long text instead of its start: for a prompt the newest turn is the one that matters.</param>
    internal string? Capture(string? text, bool keepEnd = false)
    {
        if (!_options.CaptureContent || _scrubber is null || string.IsNullOrEmpty(text))
        {
            return null;
        }

        var truncated = text.Length <= _options.MaxContentLength
            ? text
            : keepEnd ? text[^_options.MaxContentLength..] : text[.._options.MaxContentLength];
        string scrubbed;
        try
        {
            scrubbed = _scrubber.Scrub(truncated);
        }
        catch (Exception)
        {
            // Never attach text that could not be redacted.
            return null;
        }

        return scrubbed.Length <= _options.MaxContentLength
            ? scrubbed
            : keepEnd ? scrubbed[^_options.MaxContentLength..] : scrubbed[.._options.MaxContentLength];
    }
}

/// <summary>
/// One model request: its span, clock, time to first token, retries and result. Disposing finishes the call (outcome
/// <c>ok</c> unless a failure or cancellation was reported); finishing twice is harmless. Never carries prompt or response text
/// unless content capture is on.
/// </summary>
public sealed class ModelCallScope : IDisposable
{
    private readonly ModelCallTelemetry _owner;
    private readonly Activity? _activity;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly string _provider;
    private readonly string _requestModel;
    private readonly string? _agentName;
    private string? _responseModel;
    private string? _finishReason;
    private int _retries;
    private bool _firstToken;
    private double? _ttft;
    private double? _elapsedSeconds;
    private Exception? _failure;
    private bool _cancelled;
    private bool _finished;
    private string? _providerLabel;
    private string? _modelLabel;
    private bool _usageRecorded;

    internal ModelCallScope(
        ModelCallTelemetry owner,
        Activity? parent,
        string? provider,
        string? requestModel,
        string? agentName,
        string? tenantId,
        bool streaming,
        string? sessionId = null)
    {
        _owner = owner;
        _agentName = agentName;
        _provider = ModelMetricLabels.Normalize(provider);
        _requestModel = string.IsNullOrWhiteSpace(requestModel) ? ModelMetricLabels.Unknown : requestModel.Trim();

        var name = $"chat {_requestModel}";
        _activity = parent is null
            ? LariDiagnostics.ActivitySource.StartActivity(name, ActivityKind.Client)
            : LariDiagnostics.ActivitySource.StartActivity(name, ActivityKind.Client, parent.Context);
        if (_activity is null)
        {
            return;
        }

        _activity.SetTag("gen_ai.operation.name", "chat");
        _activity.SetTag("gen_ai.provider.name", _provider);
        _activity.SetTag("gen_ai.system", _provider);
        _activity.SetTag("gen_ai.request.model", _requestModel);
        _activity.SetTag("lari.model.streaming", streaming);
        if (!string.IsNullOrWhiteSpace(agentName))
        {
            _activity.SetTag("lari.agent.name", agentName);
        }

        _activity.SetTag("lari.tenant.hash", owner.TenantHash(tenantId));
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            // On spans only: a session id is unbounded, so it is never a metric label.
            _activity.SetTag("lari.session.id", sessionId);
        }
    }

    /// <summary>The span, or <c>null</c> when nothing listens.</summary>
    public Activity? Activity => _activity;

    /// <summary>Observes one streamed update: the first text, reasoning or tool call marks the time to first token.</summary>
    public void OnUpdate(ChatResponseUpdate update)
    {
        if (update.ModelId is { Length: > 0 } modelId)
        {
            _responseModel ??= modelId;
        }

        if (update.FinishReason is { } finish)
        {
            _finishReason = finish.Value;
        }

        if (_firstToken)
        {
            return;
        }

        foreach (var content in update.Contents)
        {
            if (content is TextContent { Text.Length: > 0 }
                or TextReasoningContent { Text.Length: > 0 }
                or FunctionCallContent)
            {
                _firstToken = true;
                _ttft = Stopwatch.GetElapsedTime(_started).TotalSeconds;
                _activity?.AddEvent(new ActivityEvent("first_token"));
                _activity?.SetTag("lari.model.time_to_first_token_s", Math.Round(_ttft.Value, 4));
                return;
            }
        }
    }

    /// <summary>The model request is sent again after a context-length rejection and compaction: the same span, one more retry.</summary>
    public void RecordRetry()
    {
        _retries++;
        _responseModel = null;
        _activity?.SetTag("lari.model.retries", _retries);
    }

    internal void CaptureInput(IEnumerable<ChatMessage> messages)
    {
        if (_activity is null || !_owner.Options.CaptureContent)
        {
            return;
        }

        var captured = _owner.Capture(string.Join("\n", messages.Select(message => $"{message.Role.Value}: {message.Text}")), keepEnd: true);
        if (captured is not null)
        {
            _activity.AddEvent(new ActivityEvent("gen_ai.input", tags: new ActivityTagsCollection { ["gen_ai.input.messages"] = captured }));
        }
    }

    /// <summary>Attaches the response text when content capture is on.</summary>
    public void CaptureOutput(string? text)
    {
        if (_activity is null)
        {
            return;
        }

        var captured = _owner.Capture(text);
        if (captured is not null)
        {
            _activity.AddEvent(new ActivityEvent("gen_ai.output", tags: new ActivityTagsCollection { ["gen_ai.output.messages"] = captured }));
        }
    }

    /// <summary>The stream ended (normally or not): freezes the duration so the work that follows is not counted as model time.</summary>
    public void StreamEnded() => _elapsedSeconds ??= Stopwatch.GetElapsedTime(_started).TotalSeconds;

    /// <summary>
    /// Records the failure of the call. A cancellation is recorded as cancelled, not as a failure.
    /// </summary>
    public void Fail(Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            _cancelled = true;
            StreamEnded();
            return;
        }

        _failure = exception;
        StreamEnded();
    }

    /// <summary>Records that the call was cancelled.</summary>
    public void MarkCancelled()
    {
        _cancelled = true;
        StreamEnded();
    }

    /// <summary>
    /// Records the usage the provider reported: token metrics, cost and unpriced metrics, and the span attributes. Called once
    /// from the run loop's usage accounting, so the metrics match the usage ledger.
    /// </summary>
    public void RecordUsage(
        string? provider,
        string? model,
        UsageDetails usage,
        decimal? cost,
        string? currency,
        bool unpriced,
        bool partial)
    {
        if (_usageRecorded)
        {
            return;
        }

        _usageRecorded = true;
        _providerLabel = _owner.Labels.Provider(provider ?? _provider);
        _modelLabel = _owner.Labels.Model(model ?? _responseModel ?? _requestModel);
        var cacheWrite = ModelCallTelemetry.CacheWriteOf(usage);
        ModelCallTelemetry.RecordTokens(
            _providerLabel, _modelLabel, usage.InputTokenCount, usage.OutputTokenCount, usage.CachedInputTokenCount, cacheWrite, usage.ReasoningTokenCount);
        ModelCallTelemetry.RecordCost(_providerLabel, _modelLabel, cost, currency, unpriced, agent: _owner.Labels.Agent(_agentName));

        if (_activity is null)
        {
            return;
        }

        SetIfPresent("gen_ai.usage.input_tokens", usage.InputTokenCount);
        SetIfPresent("gen_ai.usage.output_tokens", usage.OutputTokenCount);
        SetIfPresent("gen_ai.usage.cache_read.input_tokens", usage.CachedInputTokenCount);
        SetIfPresent("gen_ai.usage.cache_creation.input_tokens", cacheWrite);
        SetIfPresent("lari.model.usage.cache_read_tokens", usage.CachedInputTokenCount);
        SetIfPresent("lari.model.usage.cache_write_tokens", cacheWrite);
        SetIfPresent("lari.model.usage.reasoning_tokens", usage.ReasoningTokenCount);
        if (ModelCallTelemetry.CacheHitRatio(provider, usage.InputTokenCount, usage.CachedInputTokenCount, cacheWrite) is { } hitRatio)
        {
            _activity.SetTag("lari.model.usage.cache_hit_ratio", Math.Round(hitRatio, 4));
        }

        if (cost is { } value)
        {
            _activity.SetTag("lari.model.cost", (double)value);
            _activity.SetTag("lari.model.cost.currency", ModelCallTelemetry.NormalizeCurrency(currency));
        }

        if (unpriced)
        {
            _activity.SetTag("lari.model.priced", false);
        }

        if (partial)
        {
            _activity.SetTag("lari.model.usage.partial", true);
        }
    }

    private void SetIfPresent(string tag, long? value)
    {
        if (value is { } number)
        {
            _activity!.SetTag(tag, number);
        }
    }

    /// <summary>Ends the call: outcome, duration and call metrics, span status and end time. Idempotent.</summary>
    public void Complete()
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        StreamEnded();
        var outcome = _failure is not null
            ? LariDiagnostics.ModelOutcomeError
            : _cancelled ? LariDiagnostics.ModelOutcomeCancelled : LariDiagnostics.ModelOutcomeOk;
        var providerLabel = _providerLabel ?? _owner.Labels.Provider(_provider);
        var modelLabel = _modelLabel ?? _owner.Labels.Model(_responseModel ?? _requestModel);

        LariDiagnostics.ModelCallsCounter.Add(
            1,
            new KeyValuePair<string, object?>("provider", providerLabel),
            new KeyValuePair<string, object?>("model", modelLabel),
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("purpose", ModelPurpose.Chat));
        LariDiagnostics.ModelCallDurationHistogram.Record(
            _elapsedSeconds!.Value,
            new KeyValuePair<string, object?>("provider", providerLabel),
            new KeyValuePair<string, object?>("model", modelLabel),
            new KeyValuePair<string, object?>("outcome", outcome));
        if (_ttft is { } ttft)
        {
            LariDiagnostics.ModelTimeToFirstTokenHistogram.Record(
                ttft,
                new KeyValuePair<string, object?>("provider", providerLabel),
                new KeyValuePair<string, object?>("model", modelLabel));
        }

        if (_activity is null)
        {
            return;
        }

        if (_responseModel is not null)
        {
            _activity.SetTag("gen_ai.response.model", _responseModel);
        }

        if (_finishReason is not null)
        {
            _activity.SetTag("gen_ai.response.finish_reasons", new[] { _finishReason });
        }

        if (_retries > 0)
        {
            _activity.SetTag("lari.model.retries", _retries);
        }

        if (_failure is { } failure)
        {
            var failureType = failure.GetType();
            var type = failureType.FullName ?? failureType.Name;
            _activity.SetTag("error.type", type);
            if (failure is HttpRequestException { StatusCode: { } status })
            {
                _activity.SetTag("http.response.status_code", (int)status);
            }

            // The type only. The message can hold provider output, so it is not put on the span unless content capture is on.
            var tags = new ActivityTagsCollection { ["exception.type"] = type };
            if (_owner.Capture(failure.Message) is { } message)
            {
                tags["exception.message"] = message;
            }

            _activity.AddEvent(new ActivityEvent("exception", tags: tags));
            _activity.SetStatus(ActivityStatusCode.Error);
        }
        else if (_cancelled)
        {
            _activity.SetTag("lari.model.cancelled", true);
        }

        _activity.SetEndTime(_activity.StartTimeUtc + TimeSpan.FromSeconds(_elapsedSeconds!.Value));
        _activity.Stop();
    }

    /// <inheritdoc />
    public void Dispose() => Complete();
}
