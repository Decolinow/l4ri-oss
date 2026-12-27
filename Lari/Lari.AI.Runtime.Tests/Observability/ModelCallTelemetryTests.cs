using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Observability.Domain;
using Lari.AI.Core.Observability.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary>
/// Model-call spans and metrics, produced in the run loop for every provider: provider and model, token counts, cost, timing,
/// retries and errors; no prompt or response text by default; and bounded label cardinality. The meter is process-wide, so
/// every test uses its own provider and model names and reads only its own measurements.
/// </summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class ModelCallTelemetryTests
{
    private const string Tenant = "tenant-secret-id";
    private const string PromptText = "PROMPT-SECRET-TEXT what is the capital";
    [Theory]
    [InlineData("anthropic", 100, 900, 0, 0.9)]
    [InlineData("Anthropic", 50, 0, 950, 0.0)]
    [InlineData("anthropic", 100, 300, 600, 0.3)]
    public void CacheHitRatio_ForAnthropicIsReadOverUncachedPlusReadPlusWrite(string provider, long input, long read, long write, double expected)
        => Assert.Equal(expected, ModelCallTelemetry.CacheHitRatio(provider, input, read, write)!.Value, 6);

    [Fact]
    public void CacheHitRatio_IsNotDefinedWithoutCacheTokensOrForOtherProviders()
    {
        Assert.Null(ModelCallTelemetry.CacheHitRatio("anthropic", 100, 0, 0));
        Assert.Null(ModelCallTelemetry.CacheHitRatio("anthropic", null, null, null));
        // Their input figure may already include the cached tokens, so a ratio would be wrong.
        Assert.Null(ModelCallTelemetry.CacheHitRatio("openrouter", 100, 900, 0));
    }

    [Fact]
    public async Task ARun_ProducesOneModelCallSpanUnderTheRunSpanWithGenAiAttributesAndNoContent()
    {
        var (provider, model) = Names();
        using var capture = new Capture(provider, model);

        var events = await RunAsync(provider, model, new FakeChat(provider, model));

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        var span = Assert.Single(capture.Spans);
        var run = Assert.Single(capture.Runs);
        Assert.Equal($"chat {model}", span.OperationName);
        Assert.Equal(run.SpanId, span.ParentSpanId);
        Assert.Equal(run.TraceId, span.TraceId);
        Assert.Equal(ActivityKind.Client, span.Kind);
        Assert.Equal("chat", span.GetTagItem("gen_ai.operation.name"));
        Assert.Equal(provider, span.GetTagItem("gen_ai.provider.name"));
        Assert.Equal(provider, span.GetTagItem("gen_ai.system"));
        Assert.Equal(model, span.GetTagItem("gen_ai.request.model"));
        Assert.Equal(model + "-served", span.GetTagItem("gen_ai.response.model"));
        Assert.Equal(11L, span.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(7L, span.GetTagItem("gen_ai.usage.output_tokens"));
        Assert.Equal(3L, span.GetTagItem("lari.model.usage.cache_read_tokens"));
        Assert.Equal(2L, span.GetTagItem("lari.model.usage.reasoning_tokens"));
        Assert.Equal(new[] { "stop" }, span.GetTagItem("gen_ai.response.finish_reasons"));
        Assert.Equal(true, span.GetTagItem("lari.model.streaming"));
        Assert.Equal("agent-" + model, span.GetTagItem("lari.agent.name"));
        Assert.NotNull(span.GetTagItem("lari.model.time_to_first_token_s"));
        Assert.Contains(span.Events, e => e.Name == "first_token");
        Assert.Equal(ActivityStatusCode.Unset, span.Status);

        // The tenant is a hash, never the raw id; there is no prompt or response text anywhere on the span.
        Assert.Equal(TenantHash.Compute(Tenant), span.GetTagItem("lari.tenant.hash"));
        Assert.DoesNotContain(Tenant, Everything(span));
        Assert.DoesNotContain("SECRET-TEXT", Everything(span));
        Assert.DoesNotContain(span.Events, e => e.Name is "gen_ai.input" or "gen_ai.output");
    }

    [Fact]
    public async Task ARun_RecordsCallsDurationFirstTokenAndTokensByDirection()
    {
        var (provider, model) = Names();
        using var capture = new Capture(provider, model);

        await RunAsync(provider, model, new FakeChat(provider, model));

        Assert.Equal(1, capture.Sum("lari.model.calls", ("outcome", "ok"), ("purpose", "chat")));
        Assert.Equal(1, capture.Count("lari.model.call.duration"));
        Assert.Equal(1, capture.Count("lari.model.time_to_first_token"));
        Assert.Equal(11, capture.Sum("lari.model.tokens", ("direction", "input")));
        Assert.Equal(7, capture.Sum("lari.model.tokens", ("direction", "output")));
        Assert.Equal(3, capture.Sum("lari.model.tokens", ("direction", "cache_read")));
        Assert.Equal(2, capture.Sum("lari.model.tokens", ("direction", "reasoning")));
        // No price and no pricing service: neither a cost nor an unpriced call.
        Assert.Equal(0, capture.Sum("lari.model.cost"));
        Assert.Equal(0, capture.Sum("lari.model.unpriced_calls"));
        // Only the fixed label names exist: no run, user or tenant identifier is ever a label.
        Assert.All(capture.Measurements, m => Assert.All(m.Tags.Keys, key => Assert.Contains(key, new[] { "provider", "model", "outcome", "direction", "currency", "purpose", "agent" })));
        // The run loop's own calls are chat.
        Assert.All(capture.Measurements.Where(m => m.Tags.ContainsKey("direction")), m => Assert.Equal("chat", m.Tags["purpose"]));
    }

    [Fact]
    public async Task APricedModel_RecordsCostInTheBillingCurrency_AndAnUnpricedOneIsCounted()
    {
        var (provider, model) = Names();
        using var capture = new Capture(provider, model);
        var pricing = new Mock<IPricingService>();
        pricing
            .Setup(p => p.GetPricingAsync(provider, model + "-served", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPricing(model, PricePer1MInput: 1_000_000m, PricePer1MOutput: 2_000_000m, Currency: "EUR"));

        await RunAsync(provider, model, new FakeChat(provider, model), pricing: pricing.Object);

        // 11 input tokens at 1 EUR per token and 7 output tokens at 2 EUR per token (cache reads priced separately or at zero).
        Assert.True(capture.Sum("lari.model.cost", ("currency", "EUR")) > 0);
        Assert.True(capture.Sum("lari.model.cost", ("agent", "agent-" + model)) > 0);
        Assert.Equal(0, capture.Sum("lari.model.unpriced_calls"));

        var (otherProvider, otherModel) = Names();
        using var otherCapture = new Capture(otherProvider, otherModel);
        var empty = new Mock<IPricingService>();
        empty.Setup(p => p.GetPricingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((ModelPricing?)null);

        await RunAsync(otherProvider, otherModel, new FakeChat(otherProvider, otherModel), pricing: empty.Object);

        Assert.Equal(1, otherCapture.Sum("lari.model.unpriced_calls"));
        Assert.Equal(0, otherCapture.Sum("lari.model.cost"));
        Assert.Contains(otherCapture.Spans, span => Equals(span.GetTagItem("lari.model.priced"), false));
    }

    [Fact]
    public async Task AFailingProvider_MarksTheSpanAsErrorWithTheExceptionTypeOnly()
    {
        var (provider, model) = Names();
        using var capture = new Capture(provider, model);

        var events = await RunAsync(provider, model, new FakeChat(provider, model) { FailWith = new InvalidOperationException("provider said: PROMPT-SECRET-TEXT and a key sk-123") });

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed);
        var span = Assert.Single(capture.Spans);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Null(span.StatusDescription);
        Assert.Equal(typeof(InvalidOperationException).FullName, span.GetTagItem("error.type"));
        var exception = Assert.Single(span.Events, e => e.Name == "exception");
        Assert.Equal(typeof(InvalidOperationException).FullName, exception.Tags.Single(t => t.Key == "exception.type").Value);
        Assert.DoesNotContain("sk-123", Everything(span));
        Assert.DoesNotContain("SECRET-TEXT", Everything(span));
        Assert.Equal(1, capture.Sum("lari.model.calls", ("outcome", "error")));
        Assert.Equal(0, capture.Sum("lari.model.calls", ("outcome", "ok")));
    }

    [Fact]
    public async Task AContextLengthRejection_IsARetryOnTheSameSpan_NotASecondSpan()
    {
        var (provider, model) = Names();
        using var capture = new Capture(provider, model);
        var chat = new FakeChat(provider, model) { FailFirstWith = new InvalidOperationException("maximum context length exceeded: prompt is too long") };

        var events = await RunAsync(provider, model, chat);

        Assert.Equal(2, chat.Calls);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        var span = Assert.Single(capture.Spans);
        Assert.Equal(1, span.GetTagItem("lari.model.retries"));
        Assert.Equal(1, capture.Sum("lari.model.calls", ("outcome", "ok")));
    }

    [Fact]
    public async Task WithCaptureContent_TheSpanGetsTruncatedRedactedContent()
    {
        var (provider, model) = Names();
        using var capture = new Capture(provider, model);
        var telemetry = new ModelCallTelemetry(
            new ModelCallTelemetryOptions { CaptureContent = true, MaxContentLength = 40 },
            new MarkingScrubber());

        await RunAsync(provider, model, new FakeChat(provider, model), telemetry: telemetry);

        var span = Assert.Single(capture.Spans);
        var input = Assert.Single(span.Events, e => e.Name == "gen_ai.input");
        var output = Assert.Single(span.Events, e => e.Name == "gen_ai.output");
        var inputText = (string)input.Tags.Single(t => t.Key == "gen_ai.input.messages").Value!;
        var outputText = (string)output.Tags.Single(t => t.Key == "gen_ai.output.messages").Value!;
        // Redacted, and cut to the limit: the prompt keeps its end (the newest turn), the response its start.
        Assert.Contains("[scrubbed]", inputText);
        Assert.EndsWith("what is the capital", inputText);
        Assert.StartsWith("REPLY-[scrubbed]", outputText);
        Assert.DoesNotContain("SECRET", inputText + outputText);
        Assert.True(inputText.Length <= 40);
        Assert.True(outputText.Length <= 40);
    }

    [Fact]
    public async Task WithCaptureContentButNoScrubber_NothingIsCaptured()
    {
        var (provider, model) = Names();
        using var capture = new Capture(provider, model);
        var telemetry = new ModelCallTelemetry(new ModelCallTelemetryOptions { CaptureContent = true }, scrubber: null);

        await RunAsync(provider, model, new FakeChat(provider, model), telemetry: telemetry);

        var span = Assert.Single(capture.Spans);
        Assert.DoesNotContain(span.Events, e => e.Name is "gen_ai.input" or "gen_ai.output");
        Assert.DoesNotContain("SECRET-TEXT", Everything(span));
    }

    [Fact]
    public async Task ASupportingCall_ReportsItsTokensAndCostThroughTheUsageRecorder()
    {
        var (provider, model) = Names();
        using var capture = new Capture(provider, model);
        var recorder = new Lari.AI.Runtime.Billing.Application.DefaultModelCallUsageRecorder();

        await recorder.RecordAsync(
            EmbeddingUsagePurpose.ChatCompletion,
            provider,
            model,
            new UsageDetails { InputTokenCount = 40, OutputTokenCount = 9 },
            TestContext.Current.CancellationToken);

        Assert.Equal(40, capture.Sum("lari.model.tokens", ("direction", "input")));
        Assert.Equal(9, capture.Sum("lari.model.tokens", ("direction", "output")));
    }

    [Fact]
    public void LabelCardinality_IsCapped_AndFurtherValuesBecomeOther()
    {
        var provider = $"cap-provider-{Guid.NewGuid():N}";
        var model = $"cap-model-{Guid.NewGuid():N}";
        using var capture = new Capture(provider, model, matchByPrefix: true);
        var telemetry = new ModelCallTelemetry(new ModelCallTelemetryOptions { MaxLabelValues = 3 });

        for (var i = 0; i < 20; i++)
        {
            telemetry.RecordSupportingUsage(provider, $"{model}-{i}", new UsageDetails { InputTokenCount = 1 }, null, null, unpriced: false);
        }

        var models = capture.Measurements.Select(m => m.Tags["model"]).Distinct().ToList();
        Assert.Equal(4, models.Count);
        Assert.Contains(ModelMetricLabels.Other, models);
        Assert.Equal(20, capture.Sum("lari.model.tokens"));
    }

    [Fact]
    public void NormalizeAndTenantHash_AreStableAndBounded()
    {
        Assert.Equal("gpt-4o-mini", ModelMetricLabels.Normalize("  GPT-4o-Mini "));
        Assert.Equal("a_b_c", ModelMetricLabels.Normalize("a b\nc"));
        Assert.Equal(ModelMetricLabels.Unknown, ModelMetricLabels.Normalize(" "));
        Assert.Equal(64, ModelMetricLabels.Normalize(new string('x', 500)).Length);

        Assert.Equal(TenantHash.Compute("acme"), TenantHash.Compute("acme"));
        Assert.NotEqual(TenantHash.Compute("acme"), TenantHash.Compute("acme", "salt"));
        Assert.Equal(12, TenantHash.Compute("acme").Length);
        Assert.DoesNotContain("acme", TenantHash.Compute("acme"));
        Assert.Equal(TenantHash.Unknown, TenantHash.Compute(null));
    }

    private static (string Provider, string Model) Names()
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        return ($"prov-{id}", $"model-{id}");
    }

    private static string Everything(Activity span)
        => string.Join("|", span.TagObjects.Select(t => $"{t.Key}={t.Value}")
            .Concat(span.Events.SelectMany(e => e.Tags.Select(t => $"{t.Key}={t.Value}")))
            .Append(span.DisplayName)
            .Append(span.StatusDescription ?? string.Empty));

    private static async Task<List<AgentRunEvent>> RunAsync(
        string provider,
        string model,
        FakeChat chat,
        IPricingService? pricing = null,
        ModelCallTelemetry? telemetry = null)
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("agent-" + model, "Desc", "System") with { ModelId = model, TenantId = Tenant };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(chat),
            pricingService: pricing,
            modelTelemetry: telemetry);
        return await runtime
            .RunAsync(new AgentRunRequest(agent.Id, PromptText) { TenantId = Tenant, UserId = "user-1" }, cancellationToken: token)
            .ToListAsync(cancellationToken: token);
    }

    private sealed class MarkingScrubber : IModelCallContentScrubber
    {
        public string Scrub(string text) => text.Replace("SECRET", "[scrubbed]", StringComparison.Ordinal);
    }

    private sealed class FakeChat(string provider, string model) : IChatClient
    {
        public Exception? FailWith { get; init; }
        public Exception? FailFirstWith { get; init; }
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            await Task.Yield();
            if (FailWith is not null)
            {
                throw FailWith;
            }

            if (FailFirstWith is not null && Calls == 1)
            {
                throw FailFirstWith;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "REPLY-SECRET-TEXT") { ModelId = model + "-served" };
            yield return new ChatResponseUpdate(ChatRole.Assistant, " the capital is") { FinishReason = ChatFinishReason.Stop };
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents =
                [
                    new UsageContent(new UsageDetails
                    {
                        InputTokenCount = 11,
                        OutputTokenCount = 7,
                        TotalTokenCount = 18,
                        CachedInputTokenCount = 3,
                        ReasoningTokenCount = 2,
                    }),
                ],
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata(provider, new Uri("https://example.invalid"), model) : null;

        public void Dispose()
        {
        }
    }

    /// <summary>Collects this test's spans and measurements (matched by its unique provider and model names).</summary>
    private sealed class Capture : IDisposable
    {
        private readonly ActivityListener _activities;
        private readonly MeterListener _meters = new();
        private readonly string _provider;
        private readonly bool _prefix;

        public Capture(string provider, string model, bool matchByPrefix = false)
        {
            _provider = provider;
            _prefix = matchByPrefix;
            _activities = new ActivityListener
            {
                ShouldListenTo = source => source.Name == LariDiagnostics.ServiceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.OperationName == $"chat {model}" && !matchByPrefix)
                    {
                        lock (Spans) Spans.Add(activity);
                    }
                    else if (activity.OperationName == "AgentRun" && activity.GetTagItem("lari.agent.name")?.ToString() == "agent-" + model)
                    {
                        lock (Runs) Runs.Add(activity);
                    }
                },
            };
            ActivitySource.AddActivityListener(_activities);

            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name.StartsWith("lari.model.", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
            _meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
            _meters.Start();
        }

        public List<Activity> Spans { get; } = [];

        public List<Activity> Runs { get; } = [];

        public List<Measurement> Measurements { get; } = [];

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = new Dictionary<string, string>();
            foreach (var tag in tags)
            {
                map[tag.Key] = tag.Value?.ToString() ?? string.Empty;
            }

            if (!map.TryGetValue("provider", out var provider)
                || !(_prefix ? provider.StartsWith(_provider, StringComparison.Ordinal) : provider == _provider))
            {
                return;
            }

            lock (Measurements) Measurements.Add(new Measurement(instrument.Name, value, map));
        }

        public double Sum(string instrument, params (string Key, string Value)[] filters)
            => Matching(instrument, filters).Sum(m => m.Value);

        public int Count(string instrument) => Matching(instrument, []).Count();

        private IEnumerable<Measurement> Matching(string instrument, (string Key, string Value)[] filters)
        {
            lock (Measurements)
            {
                return Measurements
                    .Where(m => m.Instrument == instrument && filters.All(f => m.Tags.TryGetValue(f.Key, out var value) && value == f.Value))
                    .ToList();
            }
        }

        public void Dispose()
        {
            _activities.Dispose();
            _meters.Dispose();
        }
    }

    private sealed record Measurement(string Instrument, double Value, Dictionary<string, string> Tags);
}
