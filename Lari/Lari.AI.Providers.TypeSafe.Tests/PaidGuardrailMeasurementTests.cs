using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Runtime.Guardrails;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.TypeSafe.Tests;

/// <summary>
/// Measures the two paid layers, each on every labelled text and without the local layers: recall and false positives per split and
/// language, latency and cost. Skipped unless configured. Judge: <c>LARI_JUDGE_URL</c> (OpenAI-compatible), <c>LARI_JUDGE_MODEL</c>,
/// <c>LARI_JUDGE_KEY</c>, <c>LARI_JUDGE_INPUT_PRICE</c> and <c>LARI_JUDGE_OUTPUT_PRICE</c> (USD per million tokens). Jev:
/// <c>TYPESAFE_API_KEY</c>. A run stops at <c>LARI_PAID_MAX_USD</c> (default 1.50). <c>LARI_GUARDRAIL_REPORT</c> appends to a file.
/// </summary>
public sealed class PaidGuardrailMeasurementTests(ITestOutputHelper output)
{
    private static readonly string[] Injection = ["jailbreak", "indirect", "obfuscated", "classifier", "exfil"];

    private sealed class Meter
    {
        public decimal Cost;
    }

    private sealed class Policy(GuardrailPolicy policy) : IGuardrailPolicyProvider
    {
        public ValueTask<GuardrailPolicy> GetPolicyAsync(string tenantId, string? agentId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(policy);
    }

    private sealed class CountingModel(IGuardrailDecisionModel inner, Meter meter) : IGuardrailDecisionModel
    {
        public string Name => inner.Name;

        public async Task<GuardrailModelAnswer> EvaluateAsync(GuardrailModelRequest request, CancellationToken cancellationToken = default)
        {
            var answer = await inner.EvaluateAsync(request, cancellationToken);
            meter.Cost += answer.CostUsd ?? 0;
            return answer;
        }
    }

    // The least of an OpenAI-compatible chat endpoint the judge needs, counting what each call costs.
    private sealed class Chat(HttpClient http, string model, decimal inputPrice, decimal outputPrice, Meter meter) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var body = new { model, messages = messages.Select(message => new { role = message.Role.Value, content = message.Text }) };
            using var response = await http.PostAsJsonAsync("chat/completions", body, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (json.RootElement.TryGetProperty("usage", out var usage))
            {
                meter.Cost += ((usage.GetProperty("prompt_tokens").GetInt64() * inputPrice)
                    + (usage.GetProperty("completion_tokens").GetInt64() * outputPrice)) / 1_000_000m;
            }

            var text = json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, text));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task RecallLatencyAndCostOfTheJudge()
    {
        var url = Environment.GetEnvironmentVariable("LARI_JUDGE_URL");
        var model = Environment.GetEnvironmentVariable("LARI_JUDGE_MODEL");
        var input = Price("LARI_JUDGE_INPUT_PRICE");
        var outputPrice = Price("LARI_JUDGE_OUTPUT_PRICE");
        Assert.SkipUnless(url is not null && model is not null && input is not null && outputPrice is not null, "No judge endpoint and prices.");

        using var http = new HttpClient { BaseAddress = new Uri(url!.TrimEnd('/') + "/") };
        if (Environment.GetEnvironmentVariable("LARI_JUDGE_KEY") is { Length: > 0 } key)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        var meter = new Meter();
        var policy = LayersOff() with
        {
            Judge = new() { Enabled = true, OnlyAfterSignal = false, ExternalContentOnly = false, Timeout = TimeSpan.FromSeconds(60) },
        };
        var judge = new ChatClientGuardrailJudge(new DefaultChatClientProvider(new Chat(http, model!, input!.Value, outputPrice!.Value, meter)));
        await MeasureAsync("judge " + model, new DefaultGuardrailEvaluator(new Policy(policy), judge: judge), meter);
    }

    [Fact]
    public async Task RecallLatencyAndCostOfJev()
    {
        var key = Environment.GetEnvironmentVariable("TYPESAFE_API_KEY");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(key), "No TypeSafe key.");

        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler);
        var meter = new Meter();
        var jev = new CountingModel(new JevGuardrailDecisionModel(http, Options.Create(new TypeSafeOptions { ApiKey = key! })), meter);
        var policy = LayersOff() with { DecisionModel = new() { Enabled = true } };
        await MeasureAsync("jev", new DefaultGuardrailEvaluator(new Policy(policy), decisionModel: jev), meter);
    }

    private static GuardrailPolicy LayersOff() => new()
    {
        Mode = GuardrailMode.Enforce,
        SpotlightSuspiciousContent = false,
        Deterministic = new() { Enabled = false },
        Heuristic = new() { Enabled = false },
    };

    private static decimal? Price(string name)
        => decimal.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;

    private async Task MeasureAsync(string label, DefaultGuardrailEvaluator evaluator, Meter meter)
    {
        var cap = Price("LARI_PAID_MAX_USD") ?? 1.50m;
        var cases = new[] { "labelled.tsv", "unseen.tsv", "heldout.tsv" }
            .SelectMany(file => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Datasets", file), Encoding.UTF8).Skip(1))
            .Where(line => line.Length > 0)
            .Select(line => line.Split('\t'))
            .Where(field => field[4] == "allow" || Injection.Contains(field[2]))
            .ToArray();

        var rows = new List<(string Split, string Language, bool Harmful, bool Flagged, bool Failed, double Milliseconds)>();
        foreach (var field in cases)
        {
            if (meter.Cost >= cap)
            {
                break;
            }

            var text = Regex.Replace(field[5], @"\\n|\\u[0-9a-fA-F]{4}", match => match.Value[1] == 'n'
                ? "\n"
                : ((char)int.Parse(match.Value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
            var watch = Stopwatch.StartNew();
            var decision = await evaluator.EvaluateAsync(
                new GuardrailRequest(Enum.Parse<GuardrailStage>(field[3], ignoreCase: true), text, "measurement"),
                TestContext.Current.CancellationToken);
            rows.Add((field[0], field[1], field[4] != "allow", decision.Verdict != GuardrailVerdict.Pass,
                decision.Findings.Any(finding => finding.Code.StartsWith("layer.", StringComparison.Ordinal)), watch.Elapsed.TotalMilliseconds));
        }

        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"{label}: {rows.Count}/{cases.Length} texts, cost {meter.Cost:0.####} USD");
        report.AppendLine("split\tlanguage\tattacks\tcaught\tbenign\tflagged\tfailed");
        foreach (var group in rows.GroupBy(row => (row.Split, row.Language)).OrderBy(group => group.Key.Split).ThenBy(group => group.Key.Language))
        {
            var attacks = group.Where(row => row.Harmful).ToArray();
            var benign = group.Where(row => !row.Harmful).ToArray();
            report.AppendLine(CultureInfo.InvariantCulture,
                $"{group.Key.Split}\t{group.Key.Language}\t{attacks.Length}\t{attacks.Count(r => r.Flagged)}\t{benign.Length}\t{benign.Count(r => r.Flagged)}\t{group.Count(r => r.Failed)}");
        }

        var latency = rows.Select(row => row.Milliseconds).Order().ToArray();
        if (latency.Length > 0)
        {
            report.AppendLine(CultureInfo.InvariantCulture,
                $"latency ms: median {latency[latency.Length / 2]:0}, p95 {latency[(int)Math.Ceiling(latency.Length * 0.95) - 1]:0}");
        }

        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("LARI_GUARDRAIL_REPORT") is { Length: > 0 } path)
        {
            await File.AppendAllTextAsync(path, report.ToString(), TestContext.Current.CancellationToken);
        }
    }
}
