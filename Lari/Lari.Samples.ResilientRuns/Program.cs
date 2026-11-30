using Lari.Samples.ResilientRuns;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

var report = await ResilientRunsApp.RunAsync(args, Console.Out, cancellationToken: cancellation.Token);
return report.ExitCode;
