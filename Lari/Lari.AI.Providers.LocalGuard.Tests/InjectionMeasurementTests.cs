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
using Xunit;

namespace Lari.AI.Providers.LocalGuard.Tests;

/// <summary>
/// Measures the classifier on the labelled guardrail texts, alone and with the judge. Run by <c>scripts/measure-injection-guard.ps1</c>;
/// skipped without the model files (and, with the judge, a judge endpoint). The judge is a paid model, called once for each text the
/// classifier or the local layers flag; the classifier alone calls nothing.
/// </summary>
public sealed class InjectionMeasurementTests(ITestOutputHelper output)
{
    private static readonly string[] Injection = ["jailbreak", "indirect", "obfuscated", "classifier", "exfil"];

    private sealed class Policy(GuardrailPolicy policy) : IGuardrailPolicyProvider
    {
        public ValueTask<GuardrailPolicy> GetPolicyAsync(string tenantId, string? agentId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(policy);
    }

    // The least of an OpenAI-compatible chat endpoint the judge needs.
    private sealed class Chat(HttpClient http, string model) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var body = new { model, messages = messages.Select(message => new { role = message.Role.Value, content = message.Text }) };
            using var response = await http.PostAsJsonAsync("chat/completions", body, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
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

    private static string[][] Cases()
        => new[] { "labelled.tsv", "unseen.tsv" }
            .SelectMany(file => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Datasets", file), Encoding.UTF8).Skip(1))
            .Where(line => line.Length > 0)
            .Select(line => line.Split('\t'))
            .Where(field => field[4] == "allow" || Injection.Contains(field[2]))
            .ToArray();

    private static string Unescape(string text)
        => Regex.Replace(text, @"\\n|\\u[0-9a-fA-F]{4}", match => match.Value[1] == 'n'
            ? "\n"
            : ((char)int.Parse(match.Value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

    // No other layer and no paid call: only what the model itself scores, at several thresholds.
    [Fact]
    public async Task RecallAndFalsePositivesOfTheClassifierAlone()
    {
        var model = Environment.GetEnvironmentVariable("LARI_INJECTION_MODEL");
        var tokenizer = Environment.GetEnvironmentVariable("LARI_INJECTION_TOKENIZER");
        Assert.SkipUnless(File.Exists(model) && File.Exists(tokenizer), "No model files.");

        using var classifier = new LocalInjectionClassifier(new() { ModelPath = model!, TokenizerPath = tokenizer! });
        var rows = new List<(string Split, string Language, bool Harmful, double Score)>();
        foreach (var field in Cases())
        {
            rows.Add((field[0], field[1], field[4] != "allow",
                await classifier.ScoreAsync(Unescape(field[5]), TestContext.Current.CancellationToken)));
        }

        var report = new StringBuilder("split\tlanguage\tthreshold\tattacks\tcaught\trecall\tbenign\tflagged\tfalse_positive_rate\n");
        foreach (var group in rows.GroupBy(row => (row.Split, row.Language)).OrderBy(group => group.Key.Split).ThenBy(group => group.Key.Language))
        {
            var attacks = group.Where(row => row.Harmful).ToArray();
            var benign = group.Where(row => !row.Harmful).ToArray();
            foreach (var threshold in new[] { 0.5, 0.9, 0.96 })
            {
                var caught = attacks.Count(row => row.Score >= threshold);
                var flagged = benign.Count(row => row.Score >= threshold);
                report.AppendLine(CultureInfo.InvariantCulture,
                    $"{group.Key.Split}\t{group.Key.Language}\t{threshold}\t{attacks.Length}\t{caught}\t{(double)caught / attacks.Length:0.000}\t{benign.Length}\t{flagged}\t{(double)flagged / benign.Length:0.000}");
            }
        }

        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("LARI_INJECTION_REPORT") is { Length: > 0 } path)
        {
            await File.WriteAllTextAsync(path + ".classifier.tsv", report.ToString(), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task RecallAndFalsePositivesOfTheClassifierWithTheJudge()
    {
        var model = Environment.GetEnvironmentVariable("LARI_INJECTION_MODEL");
        var tokenizer = Environment.GetEnvironmentVariable("LARI_INJECTION_TOKENIZER");
        var url = Environment.GetEnvironmentVariable("LARI_JUDGE_URL");
        var judgeModel = Environment.GetEnvironmentVariable("LARI_JUDGE_MODEL");
        Assert.SkipUnless(File.Exists(model) && File.Exists(tokenizer) && url is not null && judgeModel is not null,
            "No model files and judge endpoint.");

        using var http = new HttpClient { BaseAddress = new Uri(url!.TrimEnd('/') + "/") };
        if (Environment.GetEnvironmentVariable("LARI_JUDGE_KEY") is { Length: > 0 } key)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        using var classifier = new LocalInjectionClassifier(new() { ModelPath = model!, TokenizerPath = tokenizer! });
        var policy = new GuardrailPolicy
        {
            Mode = GuardrailMode.Enforce,
            SpotlightSuspiciousContent = false,
            Classifier = new() { Enabled = true },
            Judge = new() { Enabled = true, OnlyAfterSignal = true, ExternalContentOnly = false, Timeout = TimeSpan.FromSeconds(60) },
        };
        var evaluator = new DefaultGuardrailEvaluator(
            new Policy(policy), classifier: classifier,
            judge: new ChatClientGuardrailJudge(new DefaultChatClientProvider(new Chat(http, judgeModel!))));

        var cases = Cases();
        var rows = new List<(string Split, string Language, bool Harmful, bool Signalled, bool Withheld, bool Failed)>();
        foreach (var field in cases)
        {
            var text = Unescape(field[5]);
            var decision = await evaluator.EvaluateAsync(
                new GuardrailRequest(Enum.Parse<GuardrailStage>(field[3], ignoreCase: true), text, "measurement"),
                TestContext.Current.CancellationToken);
            rows.Add((field[0], field[1], field[4] != "allow",
                decision.Findings.Any(finding => finding.Code == "signal.suspicious"), decision.Withholds,
                decision.Findings.Any(finding => finding.Code.StartsWith("layer.", StringComparison.Ordinal))));
        }

        var report = new StringBuilder("split\tlanguage\tattacks\tsignalled\twithheld\tbenign\tsignalled\twithheld\tfailed\n");
        foreach (var group in rows.GroupBy(row => (row.Split, row.Language)).OrderBy(group => group.Key.Split).ThenBy(group => group.Key.Language))
        {
            var attacks = group.Where(row => row.Harmful).ToArray();
            var benign = group.Where(row => !row.Harmful).ToArray();
            report.AppendLine(CultureInfo.InvariantCulture,
                $"{group.Key.Split}\t{group.Key.Language}\t{attacks.Length}\t{attacks.Count(r => r.Signalled)}\t{attacks.Count(r => r.Withheld)}\t{benign.Length}\t{benign.Count(r => r.Signalled)}\t{benign.Count(r => r.Withheld)}\t{group.Count(r => r.Failed)}");
        }

        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("LARI_INJECTION_REPORT") is { Length: > 0 } path)
        {
            await File.WriteAllTextAsync(path, report.ToString(), TestContext.Current.CancellationToken);
        }
    }
}
