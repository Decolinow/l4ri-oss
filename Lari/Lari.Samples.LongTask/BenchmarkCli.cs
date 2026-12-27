using System.Globalization;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Pricing;
using Lari.Samples.Common;
using Microsoft.Extensions.Configuration;

namespace Lari.Samples.LongTask;

/// <summary>The <c>bench</c> command: a paid measurement, so it needs real mode, a confirmation, a key and a spend cap.</summary>
public static class BenchmarkCli
{
    /// <summary>Name of the key variable.</summary>
    public const string ApiKeyVariable = "ANTHROPIC_API_KEY";

    /// <summary>Exit code when the measurement was not started.</summary>
    public const int NotStarted = 2;

    private const string Usage =
        "bench --max-cost <USD> [--max-case-cost <USD>] [--model <id>] [--rounds <n>] [--cases <id,id>] [--json]";

    /// <summary>Reads the arguments that follow <c>bench</c>; <c>null</c> with a message when they are not valid.</summary>
    public static BenchmarkOptions? Parse(IReadOnlyList<string> args, out string? error)
    {
        error = null;
        decimal? maxCost = null, maxCaseCost = null;
        string? model = null;
        var rounds = 1;
        IReadOnlyList<string> cases = [];
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--json") continue;
            var value = i + 1 < args.Count ? args[i + 1] : null;
            var ok = args[i] switch
            {
                "--max-cost" => (maxCost = Amount(value)) is not null,
                "--max-case-cost" => (maxCaseCost = Amount(value)) is not null,
                "--model" => (model = value) is not null,
                "--rounds" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out rounds) && rounds > 0,
                "--cases" => (cases = value?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? []).Count > 0,
                _ => false
            };
            if (!ok)
            {
                error = $"Invalid argument '{args[i]}'. Usage: {Usage}";
                return null;
            }

            i++;
        }

        var unknown = cases.Where(id => !PlanBenchmarkSuite.Cases.Any(c => c.Id == id)).ToList();
        if (unknown.Count > 0)
        {
            error = "Unknown case: " + string.Join(", ", unknown);
            return null;
        }

        if (maxCost is null)
        {
            error = "A spend cap is required. Usage: " + Usage;
            return null;
        }

        var options = new BenchmarkOptions { MaxCostUsd = maxCost.Value, Rounds = rounds, CaseIds = cases };
        if (maxCaseCost is { } perCase) options = options with { MaxCaseCostUsd = perCase };
        return model is null ? options : options with { Model = model };
    }

    private static decimal? Amount(string? value)
        => decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) && amount > 0 ? amount : null;

    /// <summary>Runs the command and returns the process exit code.</summary>
    public static async Task<int> RunAsync(
        string[] args, TextWriter output, SampleMode mode, Func<string, string?> environment, CancellationToken cancellationToken)
    {
        var console = new SampleConsole(args, output);
        var options = Parse(args.Skip(1).ToList(), out var error);
        if (options is null)
        {
            output.WriteLine(error);
            return NotStarted;
        }

        if (!mode.IsReal)
        {
            output.WriteLine($"The benchmark calls paid models. Set {SampleMode.ModeVariable}=real and {SampleMode.ConfirmCostVariable}=1.");
            return NotStarted;
        }

        if (!mode.TryConfirmCost(output)) return NotStarted;
        var key = environment(ApiKeyVariable);
        if (string.IsNullOrWhiteSpace(key))
        {
            output.WriteLine($"The benchmark needs {ApiKeyVariable} in the environment (enter it with the secure prompt, never on a command line).");
            return NotStarted;
        }

        console.Banner("work plan against a single agent", mode);
        console.Line(string.Create(CultureInfo.InvariantCulture,
            $"Spend cap {options.MaxCostUsd:0.00} USD, {options.MaxCaseCostUsd:0.00} USD per case and arm, worker {options.Model}."));
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = key, Model = options.Model, PromptCaching = true });
        var pricing = new AnthropicPricingProvider(new ConfigurationBuilder().Build());
        var report = await new BenchmarkRunner(client, pricing).RunAsync(options, cancellationToken);
        Write(console, report);
        return report.Stopped is null ? 0 : 1;
    }

    /// <summary>Prints the cases and the totals of both arms.</summary>
    public static void Write(SampleConsole console, BenchmarkReport report)
    {
        var culture = CultureInfo.InvariantCulture;
        console.Step("Cases");
        console.Table("cases", ["case", "arm", "round", "success", "usd", "seconds", "failures"], report.Rows
            .Select(r => (IReadOnlyList<string>)
            [
                r.CaseId, r.Arm, r.Round.ToString(culture), r.Success ? "yes" : "no", r.CostUsd.ToString("0.000", culture),
                r.Seconds.ToString("0", culture), string.Join("; ", r.Failures)
            ]).ToList());
        console.Step("Comparison");
        console.Table("arms", ["arm", "succeeded", "usd", "seconds"], report.Arms
            .Select(a => (IReadOnlyList<string>)
            [
                a.Arm, string.Create(culture, $"{a.Succeeded}/{a.Cases}"), a.CostUsd.ToString("0.000", culture),
                a.Seconds.ToString("0", culture)
            ]).ToList());
        console.Line(string.Create(culture, $"Spent {report.SpentUsd:0.000} USD, judge included."));
        if (report.Stopped is not null) console.Line($"Stopped early: {report.Stopped}.");
        console.Result("spentUsd", report.SpentUsd);
        console.Result("stopped", report.Stopped);
        console.WriteResults();
    }
}
