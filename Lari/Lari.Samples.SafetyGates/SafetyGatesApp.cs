using Lari.Samples.Common;

namespace Lari.Samples.SafetyGates;

/// <summary>What the three scenarios observed.</summary>
public sealed record SafetyReport(GuardrailsReport Guardrails, EvalsReport Evals, CeilingReport Ceiling);

/// <summary>Entry point of the sample. It has no real mode: every model and provider is a fake.</summary>
public static class SafetyGatesApp
{
    /// <summary>Runs the three scenarios and returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, SampleMode mode, CancellationToken cancellationToken)
    {
        var console = new SampleConsole(args, output);
        console.Banner("guardrails, evaluations and a token permission ceiling", SampleMode.Offline);
        if (mode.IsReal)
        {
            console.Line("This sample has no real mode; it runs offline.");
        }

        var report = new SafetyReport(
            await GuardrailsScenario.RunAsync(console, cancellationToken),
            await EvalsScenario.RunAsync(console, cancellationToken),
            await CeilingScenario.RunAsync(console, cancellationToken));
        console.Result("report", report);
        console.WriteResults();
        return 0;
    }
}
