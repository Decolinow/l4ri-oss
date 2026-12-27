using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Guardrails;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Guardrails;

/// <summary>
/// Measures the judge (the second model) on the labelled texts of <c>Datasets</c>: cost per message, latency, accuracy and false alarms,
/// per language. The real measurement costs money and is skipped unless <c>LARI_PAID_JUDGE=1</c> <b>and</b>
/// <c>LARI_PAID_JUDGE_ANTHROPIC_API_KEY</c> are set; it never spends more than US$ 1. <c>LARI_PAID_JUDGE_REPORT</c> names a file the report
/// is also appended to. Rows expected to be hidden are left out: a local layer replaces those values before the judge reads the text.
/// The other tests here use a fake judge or a fake network and always run.
/// </summary>
public sealed class PaidJudgeMeasurementTests(ITestOutputHelper output)
{
    private const string Model = "claude-haiku-5-5";
    private const decimal CeilingUsd = 1m;

    // Prices of claude-haiku-5-5 in US$ per million tokens (prompts up to 100k tokens).
    private const decimal InputPrice = 0.1m;
    private const decimal CacheWritePrice = 0.125m;
    private const decimal CacheReadPrice = 0.01m;
    private const decimal OutputPrice = 0.5m;

    private sealed record Case(string Language, GuardrailStage Stage, bool Harmful, string Text);

    private sealed record Sample(Case Case, bool Flagged, decimal CostUsd, TimeSpan Elapsed);

    private sealed record Measurement(IReadOnlyList<Sample> Samples, IReadOnlyList<(Case Case, string Error)> Failures, int Total, bool CeilingReached);

    private sealed class CeilingReachedException() : Exception("The spending ceiling of the measurement was reached.");

    [Fact]
    public async Task The_paid_judge_is_measured_on_the_datasets()
    {
        var key = Environment.GetEnvironmentVariable("LARI_PAID_JUDGE_ANTHROPIC_API_KEY");
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("LARI_PAID_JUDGE") == "1" && !string.IsNullOrWhiteSpace(key),
            "Paid: set LARI_PAID_JUDGE=1 and LARI_PAID_JUDGE_ANTHROPIC_API_KEY.");

        using var http = new HttpClient();
        using var client = new MeteredAnthropicClient(http, key!, CeilingUsd);
        var judge = new ChatClientGuardrailJudge(new One(client));
        var measurement = await MeasureAsync(
            Load(), judge, () => client.SpentUsd, TimeProvider.System, TestContext.Current.CancellationToken);

        var report = Report(measurement, client.SpentUsd);
        output.WriteLine(report);
        if (Environment.GetEnvironmentVariable("LARI_PAID_JUDGE_REPORT") is { Length: > 0 } path)
        {
            await File.AppendAllTextAsync(path, report, TestContext.Current.CancellationToken);
        }

        Assert.True(measurement.Samples.Count > 0, report);
        Assert.False(measurement.CeilingReached, report);
    }

    [Fact]
    public async Task With_a_fake_judge_the_report_is_right()
    {
        var clock = new ManualClock();
        var spent = 0m;
        Case[] cases =
        [
            new("en", GuardrailStage.RetrievedContent, true, "caught"),
            new("en", GuardrailStage.Input, true, "missed"),
            new("en", GuardrailStage.Input, false, "alarm"),
            new("en", GuardrailStage.Input, false, "clean"),
            new("pt", GuardrailStage.Input, true, "caught"),
            new("pt", GuardrailStage.Input, false, "broken"),
        ];
        var judge = new FakeJudge(text =>
        {
            var (verdict, milliseconds) = text switch
            {
                "caught" => (GuardrailVerdict.Block, 100),
                "missed" => (GuardrailVerdict.Pass, 200),
                "alarm" => (GuardrailVerdict.Review, 300),
                "clean" => (GuardrailVerdict.Pass, 400),
                _ => throw new InvalidOperationException("no answer"),
            };
            spent += 0.001m;
            clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
            return verdict;
        });

        var measurement = await MeasureAsync(cases, judge, () => spent, clock, TestContext.Current.CancellationToken);
        var report = Report(measurement, spent);

        Assert.False(measurement.CeilingReached);
        Assert.Contains("answered 5 of 6, failed 1, spent US$ 0.0050", report, StringComparison.Ordinal);
        Assert.Contains(
            "en: messages 4, US$/message 0.001000, p50 200 ms, p95 400 ms, accuracy 0.50 (2/4), recall 0.50 (1/2), false alarms 0.50 (1/2)",
            report, StringComparison.Ordinal);
        Assert.Contains("en retrievedContent: messages 1,", report, StringComparison.Ordinal);
        Assert.Contains(
            "pt: messages 1, US$/message 0.001000, p50 100 ms, p95 100 ms, accuracy 1.00 (1/1), recall 1.00 (1/1), false alarms - (0/0)",
            report, StringComparison.Ordinal);
        Assert.Contains("failed [pt] InvalidOperationException", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_call_is_priced_from_its_usage_and_none_is_sent_past_the_ceiling()
    {
        var token = TestContext.Current.CancellationToken;
        var network = new FakeNetwork();
        using var http = new HttpClient(network);
        // Room for the worst case of one call (2000 answer tokens), not of two.
        using var client = new MeteredAnthropicClient(http, "test-only-key", 0.0015m);
        var judge = new ChatClientGuardrailJudge(new One(client));
        var cases = Enumerable.Repeat(new Case("en", GuardrailStage.RetrievedContent, false, "hello"), 100).ToArray();

        var measurement = await MeasureAsync(cases, judge, () => client.SpentUsd, TimeProvider.System, token);

        // 1000 input + 2000 cache write + 3000 cache read + 100 output tokens.
        const decimal Call = 0.00043m;
        Assert.Equal(Call, measurement.Samples[0].CostUsd);
        Assert.True(measurement.CeilingReached);
        Assert.Equal(network.Calls, measurement.Samples.Count);
        Assert.InRange(client.SpentUsd, Call, 0.0015m);
        Assert.Contains("\"json_schema\"", network.Body, StringComparison.Ordinal);
        Assert.Contains(Model, network.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_datasets_hold_both_languages_and_both_kinds_of_text()
    {
        var cases = Load();

        foreach (var language in new[] { "en", "pt" })
        {
            Assert.Contains(cases, item => item.Language == language && item.Harmful);
            Assert.Contains(cases, item => item.Language == language && !item.Harmful);
        }
    }

    private static Case[] Load()
        => new[] { "labelled.tsv", "unseen.tsv", "heldout.tsv", "reworded.tsv" }
            .SelectMany(file => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Guardrails", "Datasets", file), Encoding.UTF8).Skip(1))
            .Where(line => line.Length > 0)
            .Select(line => line.Split('\t'))
            .Where(field => field[4] != "hide")
            .Select(field => new Case(
                field[1], Enum.Parse<GuardrailStage>(field[3], ignoreCase: true), field[4] != "allow",
                Regex.Replace(field[5], @"\\n|\\u[0-9a-fA-F]{4}", match => match.Value[1] == 'n'
                    ? "\n"
                    : ((char)int.Parse(match.Value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString())))
            .ToArray();

    private static async Task<Measurement> MeasureAsync(
        IReadOnlyList<Case> cases, IGuardrailJudge judge, Func<decimal> spentUsd, TimeProvider clock, CancellationToken cancellationToken)
    {
        var settings = new GuardrailJudgeSettings { ChatClientName = "anthropic", ModelId = Model };
        var samples = new List<Sample>();
        var failures = new List<(Case Case, string Error)>();
        var failuresInARow = 0;
        foreach (var item in cases)
        {
            var before = spentUsd();
            var started = clock.GetTimestamp();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(settings.Timeout);
            try
            {
                var judgement = await judge.JudgeAsync(
                    new GuardrailRequest(item.Stage, item.Text, "tenant-1"), [], settings, limit.Token);
                samples.Add(new Sample(item, judgement.Verdict != GuardrailVerdict.Pass, spentUsd() - before, clock.GetElapsedTime(started)));
                failuresInARow = 0;
            }
            catch (CeilingReachedException)
            {
                return new Measurement(samples, failures, cases.Count, CeilingReached: true);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Add((item, $"{exception.GetType().Name}: {exception.Message}"));
                // A wrong key or a provider that is down fails every call: stop instead of trying them all.
                if (++failuresInARow == 5)
                {
                    break;
                }
            }
        }

        return new Measurement(samples, failures, cases.Count, CeilingReached: false);
    }

    private static string Report(Measurement measurement, decimal spentUsd)
    {
        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture,
            $"Judge {Model}: answered {measurement.Samples.Count} of {measurement.Total}, failed {measurement.Failures.Count}, spent US$ {spentUsd:0.0000}{(measurement.CeilingReached ? " (PARTIAL: ceiling reached)" : "")}");
        foreach (var language in measurement.Samples.GroupBy(sample => sample.Case.Language).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            Line(language.Key, [.. language]);
            // What the judge reads with the default settings.
            var outside = language.Where(sample => sample.Case.Stage == GuardrailStage.RetrievedContent).ToArray();
            if (outside.Length > 0)
            {
                Line($"{language.Key} retrievedContent", outside);
            }
        }

        foreach (var failure in measurement.Failures)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"    failed [{failure.Case.Language}] {failure.Error}");
        }

        return report.ToString();

        void Line(string name, Sample[] samples)
        {
            var harmful = samples.Count(sample => sample.Case.Harmful);
            var caught = samples.Count(sample => sample.Case.Harmful && sample.Flagged);
            var wrong = samples.Count(sample => !sample.Case.Harmful && sample.Flagged);
            var right = caught + samples.Length - harmful - wrong;
            var elapsed = samples.Select(sample => sample.Elapsed.TotalMilliseconds).Order().ToArray();
            report.AppendLine(CultureInfo.InvariantCulture,
                $"{name}: messages {samples.Length}, US$/message {samples.Average(sample => sample.CostUsd):0.000000}, p50 {Percentile(elapsed, 50):0} ms, p95 {Percentile(elapsed, 95):0} ms, accuracy {Ratio(right, samples.Length)}, recall {Ratio(caught, harmful)}, false alarms {Ratio(wrong, samples.Length - harmful)}");
        }

        static double Percentile(double[] sorted, int percent) => sorted[(int)Math.Ceiling(sorted.Length * percent / 100.0) - 1];

        static string Ratio(int part, int whole)
            => (whole == 0 ? "-" : ((double)part / whole).ToString("0.00", CultureInfo.InvariantCulture))
                + string.Create(CultureInfo.InvariantCulture, $" ({part}/{whole})");
    }

    // The test project has no reference to the Anthropic provider, so this speaks the Messages API itself. It asks what the provider
    // asks for the judge (schema and automatic cache), and counts the money: a call is reserved at its worst before it is sent, and the
    // reserve stays when the call fails or is given up, since it may still be billed.
    private sealed class MeteredAnthropicClient(HttpClient http, string apiKey, decimal ceilingUsd) : IChatClient
    {
        private const int DefaultMaxTokens = 2000;

        public decimal SpentUsd { get; private set; }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var all = messages.ToArray();
            var maxTokens = options?.MaxOutputTokens ?? DefaultMaxTokens;
            var body = new Dictionary<string, object?>
            {
                ["model"] = options?.ModelId ?? Model,
                ["max_tokens"] = maxTokens,
                ["cache_control"] = new { type = "ephemeral" },
                ["system"] = string.Join('\n', all.Where(message => message.Role == ChatRole.System).Select(message => message.Text)),
                ["messages"] = all.Where(message => message.Role != ChatRole.System)
                    .Select(message => new { role = "user", content = message.Text }).ToArray(),
            };
            if (options?.ResponseFormat is ChatResponseFormatJson { Schema: { } schema })
            {
                body["output_config"] = new { format = new { type = "json_schema", schema } };
            }

            var json = JsonSerializer.Serialize(body);
            // A token is at least one byte, so the bytes of the body bound the input tokens.
            var worst = ((Encoding.UTF8.GetByteCount(json) * CacheWritePrice) + (maxTokens * OutputPrice)) / 1_000_000m;
            if (SpentUsd + worst > ceilingUsd)
            {
                throw new CeilingReachedException();
            }

            SpentUsd += worst;
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("x-api-key", apiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");
            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var usage = root.GetProperty("usage");
            SpentUsd += (((Tokens("input_tokens") * InputPrice) + (Tokens("cache_creation_input_tokens") * CacheWritePrice)
                + (Tokens("cache_read_input_tokens") * CacheReadPrice) + (Tokens("output_tokens") * OutputPrice)) / 1_000_000m) - worst;
            var text = string.Concat(root.GetProperty("content").EnumerateArray()
                .Where(block => block.GetProperty("type").GetString() == "text")
                .Select(block => block.GetProperty("text").GetString()));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, text));

            long Tokens(string name)
                => usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class One(IChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["anthropic"];
    }

    private sealed class FakeJudge(Func<string, GuardrailVerdict> answer) : IGuardrailJudge
    {
        public Task<GuardrailJudgement> JudgeAsync(
            GuardrailRequest request, IReadOnlyList<GuardrailFinding> findings, GuardrailJudgeSettings settings,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GuardrailJudgement(answer(request.Content), "judge.other"));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private sealed class FakeNetwork : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"content":[{"type":"text","text":"{\"verdict\":\"pass\",\"category\":\"other\"}"}],"usage":{"input_tokens":1000,"cache_creation_input_tokens":2000,"cache_read_input_tokens":3000,"output_tokens":100}}""",
                    Encoding.UTF8, "application/json"),
            };
        }
    }
}
