using Lari.Samples.ObservabilityShowcase;

// Ctrl+C cancels the optional --hold wait; every other run ends by itself.
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

var report = await ShowcaseApp.RunAsync(args, Console.Out, cancellationToken: cancellation.Token);
return report.ExitCode;
